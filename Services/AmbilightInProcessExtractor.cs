// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ambilight.Services.Extraction;
using Jellyfin.Plugin.Ambilight.Services.Ffmpeg;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ambilight.Services;

/// <summary>
/// In-process implementation of the ambilight-extractor logic in C#.
/// Produces AMb2 binary files compatible with the Rust player/C# player.
/// </summary>
public sealed class AmbilightInProcessExtractor
{
    private readonly ILogger<AmbilightInProcessExtractor> _logger;
    private readonly PluginConfiguration _config;
    private readonly string _ffmpegPath;
    private readonly Func<IReadOnlyList<string>>? _preferredRenderNodes;

    // Modest working resolution – we don't need full 4K to compute edge colors.
    private const int ExtractWidth = 320;
    private const int ExtractHeight = 180;

    // Trial run used to validate and time each extraction chain before a full extraction.
    // Frame-threaded software decoders need a few dozen frames to reach full speed, so throughput is
    // measured after TrialWarmupFrames; otherwise a short trial makes a many-core CPU look slow.
    private const int TrialFrames = 240;
    private const int TrialWarmupFrames = 48;
    private const int TrialMinTimedFrames = 48;
    private static readonly TimeSpan TrialMaxTimedDuration = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TrialTimeout = TimeSpan.FromSeconds(90);

    // Chain order decided by a trial, per ffmpeg build, setting and kind of source, kept in the data
    // folder; an entry is dropped when its chain fails during a real extraction.
    private readonly HardwareCheckStore _checks;
    private int _checkRunning;

    /// <param name="logger">Logger.</param>
    /// <param name="config">Plugin configuration (fallback when the plugin instance is not available).</param>
    /// <param name="preferredRenderNodes">DRM render nodes configured in Jellyfin's own transcoding settings, tried first for VAAPI/QSV.</param>
    public AmbilightInProcessExtractor(ILogger<AmbilightInProcessExtractor> logger, PluginConfiguration config, Func<IReadOnlyList<string>>? preferredRenderNodes = null)
    {
        _logger = logger;
        _config = config;
        _preferredRenderNodes = preferredRenderNodes;
        _ffmpegPath = ResolveFfmpegPath();
        _checks = new HardwareCheckStore(() =>
        {
            var folder = Config.AmbilightDataFolder?.Trim();
            return string.IsNullOrEmpty(folder) ? "/data/ambilight" : folder;
        });
    }

    /// <summary>State of the last "detect best extraction method" run, for the configuration page.</summary>
    public sealed class HardwareCheckStatus
    {
        public bool Running { get; set; }

        public DateTimeOffset? StartedAt { get; set; }

        public DateTimeOffset? FinishedAt { get; set; }

        /// <summary>Kinds of video (codec, pixel format, resolution class) found in the libraries.</summary>
        public int KindsToCheck { get; set; }

        /// <summary>Kinds of video already timed.</summary>
        public int KindsChecked { get; set; }

        public string? Error { get; set; }
    }

    public HardwareCheckStatus CheckStatus { get; } = new();

    /// <summary>Decisions currently known, most recent first.</summary>
    public IReadOnlyList<HardwareCheckEntry> GetHardwareChecks() => _checks.All();

    /// <summary>
    /// Forgets every decision and times the extraction methods again on <paramref name="videoPaths"/>,
    /// one video per kind (codec, pixel format, resolution class). Returns false if a check is already
    /// running.
    /// </summary>
    public bool TryStartHardwareCheck(IReadOnlyList<string> videoPaths, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _checkRunning, 1, 0) != 0)
        {
            return false;
        }

        CheckStatus.Running = true;
        CheckStatus.StartedAt = DateTimeOffset.UtcNow;
        CheckStatus.FinishedAt = null;
        CheckStatus.KindsToCheck = videoPaths.Count;
        CheckStatus.KindsChecked = 0;
        CheckStatus.Error = null;

        _ = Task.Run(async () =>
        {
            try
            {
                _checks.Clear();
                var cfg = Config;
                var zones = ComputeLedZones(
                    ExtractWidth,
                    ExtractHeight,
                    (ushort)Math.Max(0, cfg.AmbilightTopLedCount),
                    (ushort)Math.Max(0, cfg.AmbilightBottomLedCount),
                    (ushort)Math.Max(0, cfg.AmbilightLeftLedCount),
                    (ushort)Math.Max(0, cfg.AmbilightRightLedCount)).ToArray();
                var logic = ExtractionLogicFactory.Create(cfg.AmbilightExtractionMethod);
                var kinds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in videoPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (!File.Exists(path))
                        {
                            continue;
                        }

                        var source = await ProbeSourceAsync(path, cancellationToken).ConfigureAwait(false);
                        if (!kinds.Add(source.Kind))
                        {
                            continue;
                        }

                        var duration = await ProbeVideoDuration(path, cancellationToken).ConfigureAwait(false);
                        await SelectChainsAsync(path, source, duration, GetCpuFilters(), logic, zones, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        CheckStatus.KindsChecked++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                CheckStatus.Error = "cancelled";
            }
            catch (Exception ex)
            {
                CheckStatus.Error = ex.Message;
                _logger.LogError(ex, "[Ambilight] Extractor: hardware check failed");
            }
            finally
            {
                CheckStatus.Running = false;
                CheckStatus.FinishedAt = DateTimeOffset.UtcNow;
                Interlocked.Exchange(ref _checkRunning, 0);
            }
        });

        return true;
    }

    /// <summary>Result of an extraction.</summary>
    /// <param name="Success">A complete AMb3 file was written.</param>
    /// <param name="Backend">Human-readable label of the chain that produced it (e.g. "VAAPI (GPU decode + scale)").</param>
    public sealed record ExtractionOutcome(bool Success, string? Backend);

    private PluginConfiguration Config => Plugin.Instance?.Configuration ?? _config;

    public (int top, int right, int bottom, int left, string hardwareAcceleration) GetRuntimeExtractionSettings()
    {
        var cfg = Config;
        return (
            Math.Max(0, cfg.AmbilightTopLedCount),
            Math.Max(0, cfg.AmbilightRightLedCount),
            Math.Max(0, cfg.AmbilightBottomLedCount),
            Math.Max(0, cfg.AmbilightLeftLedCount),
            cfg.HardwareAcceleration ?? "auto");
    }

    private string ResolveFfmpegPath()
    {
        // 1) Try ffmpeg from PATH – this covers most native installs and some containers.
        var candidates = new List<string>();
        candidates.Add("ffmpeg");

        // 2) Common Jellyfin container locations
        candidates.Add("/usr/lib/jellyfin-ffmpeg/ffmpeg");
        candidates.Add("/usr/bin/ffmpeg");

        foreach (var candidate in candidates)
        {
            try
            {
                if (!Path.IsPathRooted(candidate))
                {
                    // Non-absolute: just try to start; if it fails, move on.
                    using var probe = Process.Start(new ProcessStartInfo
                    {
                        FileName = candidate,
                        Arguments = "-version",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    });

                    if (probe != null)
                    {
                        // Give it a very short time, then kill; existence is all we care about.
                        if (!probe.WaitForExit(1000))
                        {
                            try { probe.Kill(); } catch { /* ignore */ }
                        }

                        _logger.LogInformation("[Ambilight] Extractor: using ffmpeg from PATH: {Path}", candidate);
                        return candidate;
                    }
                }
                else
                {
                    if (File.Exists(candidate))
                    {
                        _logger.LogInformation("[Ambilight] Extractor: using ffmpeg at {Path}", candidate);
                        return candidate;
                    }
                }
            }
            catch
            {
                // Ignore and try next candidate.
            }
        }

        _logger.LogWarning("[Ambilight] Extractor: could not auto-detect ffmpeg; falling back to 'ffmpeg'. Ensure it is installed in PATH or at /usr/lib/jellyfin-ffmpeg/ffmpeg.");
        return "ffmpeg";
    }

    /// <summary>
    /// Probe video file to get the actual FPS (frames per second).
    /// Uses ffprobe to read the avg_frame_rate from the video stream.
    /// </summary>
    private async Task<float> ProbeVideoFps(string videoPath, CancellationToken cancellationToken)
    {
        const float fallbackFps = 24.0f;

        try
        {
            // Construct ffprobe path from ffmpeg path (usually in same directory)
            string ffprobePath;
            if (Path.IsPathRooted(_ffmpegPath))
            {
                // Absolute path: replace filename only, keep directory
                var dir = Path.GetDirectoryName(_ffmpegPath);
                ffprobePath = Path.Combine(dir ?? "/", "ffprobe");
            }
            else
            {
                // Relative or PATH: just use "ffprobe"
                ffprobePath = "ffprobe";
            }
            
            // ffprobe -v error -select_streams v:0 -show_entries stream=avg_frame_rate -of default=noprint_wrappers=1:nokey=1 "video.mp4"
            var ffprobe = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffprobePath,
                    Arguments = $"-v error -select_streams v:0 -show_entries stream=avg_frame_rate -of default=noprint_wrappers=1:nokey=1 \"{videoPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            ffprobe.Start();
            var output = await ffprobe.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await ffprobe.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            if (ffprobe.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                // Parse fraction like "24000/1001" or "30/1"
                var parts = output.Trim().Split('/');
                if (parts.Length == 2 && 
                    int.TryParse(parts[0], out var numerator) && 
                    int.TryParse(parts[1], out var denominator) &&
                    denominator > 0)
                {
                    var fps = (float)numerator / denominator;
                    if (fps > 0.0f && fps < 200.0f) // Sanity check
                    {
                        return fps;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Ambilight] Extractor: failed to probe FPS with ffprobe, falling back to {Fps}", fallbackFps);
        }

        _logger.LogWarning("[Ambilight] Extractor: using fallback FPS of {Fps}", fallbackFps);
        return fallbackFps;
    }

    private static HostOs CurrentOs =>
        OperatingSystem.IsWindows() ? HostOs.Windows : OperatingSystem.IsMacOS() ? HostOs.MacOs : HostOs.Linux;

    /// <summary>
    /// DRM render nodes for VAAPI/QSV: the device set in Jellyfin's transcoding settings first, then every
    /// /dev/dri/renderD* node present (Linux only).
    /// </summary>
    private IReadOnlyList<string> GetRenderNodes()
    {
        var nodes = new List<string>();
        if (CurrentOs != HostOs.Linux)
        {
            return nodes;
        }

        try
        {
            foreach (var preferred in _preferredRenderNodes?.Invoke() ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(preferred) && File.Exists(preferred) && !nodes.Contains(preferred))
                {
                    nodes.Add(preferred);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Ambilight] Extractor: could not read Jellyfin's hardware device settings");
        }

        try
        {
            if (Directory.Exists("/dev/dri"))
            {
                foreach (var node in Directory.GetFiles("/dev/dri", "renderD*").OrderBy(n => n, StringComparer.Ordinal))
                {
                    if (!nodes.Contains(node))
                    {
                        nodes.Add(node);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Ambilight] Extractor: could not list /dev/dri");
        }

        return nodes;
    }

    /// <summary>Codec, pixel format and height of the first video stream (empty values if unknown).</summary>
    private sealed record SourceInfo(string Codec, string PixelFormat, int Width, int Height, bool Hdr = false)
    {
        public bool HighBitDepth => PixelFormat.Contains("10", StringComparison.Ordinal) || PixelFormat.Contains("12", StringComparison.Ordinal);

        /// <summary>Sources of the same kind get the same extraction chain.</summary>
        public string Kind => ExtractionEstimator.Kind(Codec, PixelFormat, Width, Height, Hdr);
    }

    private async Task<SourceInfo> ProbeSourceAsync(string videoPath, CancellationToken cancellationToken)
    {
        var ffprobe = Path.IsPathRooted(_ffmpegPath)
            ? Path.Combine(Path.GetDirectoryName(_ffmpegPath) ?? "/", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe")
            : "ffprobe";
        var result = await FfmpegProcess.RunForOutputAsync(
            ffprobe,
            new[] { "-v", "error", "-select_streams", "V:0", "-show_entries", "stream=codec_name,pix_fmt,width,height,color_transfer", "-of", "json", videoPath },
            TimeSpan.FromSeconds(30),
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode == 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(result.StdOut);
                if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
                {
                    var st = streams[0];
                    string Str(string name) => st.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
                    int Int(string name) => st.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
                    return new SourceInfo(Str("codec_name"), Str("pix_fmt"), Int("width"), Int("height"), ExtractionEstimator.IsHdrTransfer(Str("color_transfer")));
                }
            }
            catch (JsonException)
            {
                // fall through
            }
        }

        _logger.LogWarning("[Ambilight] Extractor: could not probe the video stream of {Path}; assuming 8-bit", videoPath);
        return new SourceInfo(string.Empty, string.Empty, 0, 0);
    }

    /// <summary>
    /// Filters applied on the CPU to the small (extraction-size) frame, before the RGB24 conversion.
    /// Empty for now; this is the hook for per-source processing such as HDR tone mapping.
    /// Must be empty or start with a comma.
    /// </summary>
    private static string GetCpuFilters() => string.Empty;

    /// <summary>
    /// Decides which chains to use, in order, for this source. The first time a kind of video is seen
    /// (or after "Detect best extraction method"), every chain available on the machine is tried
    /// briefly, whatever the setting: decode a few seconds, compare the LED colors with a CPU decode,
    /// measure throughput. The measurements are kept per ffmpeg build, extraction logic and kind of
    /// video; the setting then only chooses among them, so changing it needs no new check.
    /// </summary>
    private async Task<(List<ExtractionChain> Chains, string Key)> SelectChainsAsync(
        string videoPath,
        SourceInfo source,
        float duration,
        string cpuFilters,
        IExtractionLogic logic,
        (int x1, int y1, int x2, int y2)[] zones,
        CancellationToken cancellationToken)
    {
        var cfg = Config;
        var setting = (cfg.HardwareAcceleration ?? "auto").Trim().ToLowerInvariant();
        var caps = await FfmpegCapabilities.DetectAsync(_ffmpegPath, cancellationToken).ConfigureAwait(false);
        string key = string.Join('|', _ffmpegPath, caps.Version, cfg.AmbilightExtractionMethod, source.Kind, cpuFilters);

        var entry = _checks.Get(key);
        if (entry == null)
        {
            entry = await MeasureAllChainsAsync(key, videoPath, source, duration, cpuFilters, caps, logic, zones, cancellationToken).ConfigureAwait(false);
        }

        var ordered = entry.Decide(setting, cfg.AllowCpuFallback);
        if (setting is not ("auto" or "none") && !entry.Trials.Any(t => t.Chain.Backend == setting))
        {
            _logger.LogWarning("[Ambilight] Extractor: hardware acceleration '{Setting}' is not available with this ffmpeg ({Version}) on this machine; using {Chain}", setting, caps.Version, ordered[0].Label);
        }

        return (ordered, key);
    }

    private async Task<HardwareCheckEntry> MeasureAllChainsAsync(
        string key,
        string videoPath,
        SourceInfo source,
        float duration,
        string cpuFilters,
        FfmpegCapabilities caps,
        IExtractionLogic logic,
        (int x1, int y1, int x2, int y2)[] zones,
        CancellationToken cancellationToken)
    {
        var cfg = Config;
        var candidates = FfmpegCommandBuilder.BuildAllCandidates(caps, CurrentOs, GetRenderNodes(), source.HighBitDepth, ExtractWidth, ExtractHeight);

        double seek = duration > 120 ? Math.Round(duration * 0.3) : 0;
        var reference = await RunTrialAsync(ExtractionChain.Cpu, videoPath, cpuFilters, seek, logic, zones, null, cancellationToken).ConfigureAwait(false);
        var runs = new List<TrialRun> { reference };
        foreach (var chain in candidates.Where(c => c.Tier != ChainTier.Cpu))
        {
            runs.Add(await RunTrialAsync(chain, videoPath, cpuFilters, seek, logic, zones, reference.Trial.Ok ? reference.Colors : null, cancellationToken).ConfigureAwait(false));
        }

        // The first trial also pays for JIT warm-up of the color computation: keep the fastest timing.
        var computeTimes = runs.Where(r => r.Trial.Ok).Select(r => r.ComputeMsPerFrame).ToList();
        double computeMsPerFrame = computeTimes.Count > 0 ? computeTimes.Min() : 0;

        var trials = runs.Select(r => r.Trial).ToList();
        var summary = string.Join("; ", trials.Select(t => t.Ok
            ? $"{t.Chain.Label}: {t.FramesPerSecond:F0} fps" + (t.MeanAbsDiff is double d ? $", color diff {d:F2}" : string.Empty) + (t.FrameShift != 0 ? $", {t.FrameShift:+0;-0} frames out of step" : string.Empty) + (ChainSelection.IsUsable(t) ? string.Empty : " (rejected)")
            : $"{t.Chain.Label}: failed ({t.Error})"));
        _logger.LogInformation(
            "[Ambilight] Extractor: hardware check for {Codec} {PixFmt} {Width}x{Height} {Range}: {Summary} -> best: {Chain}",
            source.Codec, source.PixelFormat, source.Width, source.Height, source.Hdr ? "HDR" : "SDR", summary, ChainSelection.Decide("auto", true, trials)[0].Label);

        var entry = new HardwareCheckEntry
        {
            Key = key,
            Kind = source.Kind,
            ExtractionMethod = cfg.AmbilightExtractionMethod ?? string.Empty,
            Codec = source.Codec,
            PixelFormat = source.PixelFormat,
            Width = source.Width,
            Height = source.Height,
            Hdr = source.Hdr,
            FfmpegVersion = caps.Version,
            SampleName = Path.GetFileName(videoPath),
            CheckedAt = DateTimeOffset.UtcNow,
            Trials = trials.Select(t => new HardwareCheckTrial
            {
                Chain = t.Chain,
                Ok = t.Ok,
                FramesPerSecond = Math.Round(t.FramesPerSecond),
                ColorDifference = t.MeanAbsDiff is double diff ? Math.Round(diff, 2) : null,
                Error = t.Error,
                FrameShift = t.FrameShift,
            }).ToList(),
            ComputeMsPerFrame = Math.Round(computeMsPerFrame, 3),
        };
        _checks.Set(entry);
        return entry;
    }

    private sealed record TrialRun(ChainTrial Trial, byte[] Colors, double ComputeMsPerFrame = 0);

    /// <summary>Extracts <see cref="TrialFrames"/> frames with one chain and computes their LED colors.</summary>
    private async Task<TrialRun> RunTrialAsync(
        ExtractionChain chain,
        string videoPath,
        string cpuFilters,
        double seek,
        IExtractionLogic logic,
        (int x1, int y1, int x2, int y2)[] zones,
        byte[]? referenceColors,
        CancellationToken cancellationToken)
    {
        var args = FfmpegCommandBuilder.BuildArguments(chain, videoPath, ExtractWidth, ExtractHeight, cpuFilters, seek, TrialFrames);
        int frameSize = ExtractWidth * ExtractHeight * 3;
        var frame = new byte[frameSize];
        var ledBytes = zones.Length * 3;
        var colors = new byte[TrialFrames * ledBytes];
        var zoneColors = new byte[ledBytes];
        var buffered = new byte[TrialFrames * frameSize];
        int frames = 0;

        Process process;
        try
        {
            process = FfmpegProcess.Start(_ffmpegPath, args);
        }
        catch (Exception ex)
        {
            return new TrialRun(new ChainTrial(chain, false, 0, null, ex.Message), Array.Empty<byte>());
        }

        using (process)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TrialTimeout);
            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.BaseStream;
            // Frames are buffered and their LED colors computed afterwards, so that only ffmpeg's own
            // throughput is timed: the color computation costs the same whatever the chain (and the
            // first chain tried would otherwise also pay for JIT warm-up).
            var sw = new Stopwatch();
            bool stoppedEarly = false;
            try
            {
                while (frames < TrialFrames && await ReadFrameAsync(stdout, frame, timeout.Token).ConfigureAwait(false))
                {
                    if (frames == TrialWarmupFrames)
                    {
                        sw.Start();
                    }

                    Buffer.BlockCopy(frame, 0, buffered, frames * frameSize, frameSize);
                    frames++;

                    // Slow chains (e.g. 4K decoded on the GPU but downscaled on the CPU) are timed for a
                    // few seconds only, so that checking every chain stays short.
                    if (sw.Elapsed > TrialMaxTimedDuration && frames >= TrialWarmupFrames + TrialMinTimedFrames)
                    {
                        stoppedEarly = true;
                        break;
                    }
                }

                sw.Stop();
                if (stoppedEarly)
                {
                    FfmpegProcess.KillQuietly(process);
                }

                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                FfmpegProcess.KillQuietly(process);
                cancellationToken.ThrowIfCancellationRequested();
                return new TrialRun(new ChainTrial(chain, false, 0, null, "timed out"), Array.Empty<byte>());
            }

            var stderr = await stderrTask.ConfigureAwait(false);
            if (!stoppedEarly && (process.ExitCode != 0 || frames < TrialFrames / 2))
            {
                var reason = ChainSelection.FailureReason(chain, stderr, process.ExitCode, frames);
                if (Config.Debug)
                {
                    _logger.LogInformation("[Ambilight] Extractor: trial of {Chain} failed: {Stderr}", chain.Label, stderr);
                }

                return new TrialRun(new ChainTrial(chain, false, 0, null, reason), Array.Empty<byte>());
            }

            var computeWatch = Stopwatch.StartNew();
            for (int i = 0; i < frames; i++)
            {
                Buffer.BlockCopy(buffered, i * frameSize, frame, 0, frameSize);
                logic.ComputeFrameColors(frame, ExtractWidth, ExtractHeight, zones, zoneColors);
                Buffer.BlockCopy(zoneColors, 0, colors, i * ledBytes, ledBytes);
            }

            computeWatch.Stop();
            double computeMsPerFrame = frames > 0 ? computeWatch.Elapsed.TotalMilliseconds / frames : 0;

            var used = colors.AsSpan(0, frames * ledBytes).ToArray();
            int timedFrames = frames - TrialWarmupFrames - 1;
            double fps = timedFrames > 0 && sw.Elapsed.TotalSeconds > 0 ? timedFrames / sw.Elapsed.TotalSeconds : 0;
            double? diff = null;
            int shift = 0;
            if (referenceColors != null)
            {
                (diff, shift) = ChainSelection.AlignedMeanAbsDiff(referenceColors, used, ledBytes);
            }

            return new TrialRun(new ChainTrial(chain, true, fps, diff, null, shift), used, computeMsPerFrame);
        }
    }

    private static async Task<bool> ReadFrameAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }

            total += n;
        }

        return true;
    }

    private static string? LastLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return line is { Length: > 200 } ? line[..200] : line;
    }

    private async Task<float> ProbeVideoDuration(string videoPath, CancellationToken cancellationToken)
    {
        const float fallbackDuration = 60.0f; // 1 minute fallback

        try
        {
            // Construct ffprobe path from ffmpeg path
            string ffprobePath;
            if (Path.IsPathRooted(_ffmpegPath))
            {
                var dir = Path.GetDirectoryName(_ffmpegPath);
                ffprobePath = Path.Combine(dir ?? "/", "ffprobe");
            }
            else
            {
                ffprobePath = "ffprobe";
            }
            
            // ffprobe -v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 "video.mp4"
            var ffprobe = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffprobePath,
                    Arguments = $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{videoPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            ffprobe.Start();
            var output = await ffprobe.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await ffprobe.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

            if (ffprobe.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
            {
                if (float.TryParse(output.Trim(), out var duration) && duration > 0.0f)
                {
                    return duration;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Ambilight] Extractor: Failed to probe video duration for {Path}", videoPath);
        }

        return fallbackDuration;
    }

    /// <summary>
    /// Extracts the ambilight data of a video. Tries the chains decided by <see cref="SelectChainsAsync"/>
    /// in order: when ffmpeg fails with one (driver issue, unsupported codec on the GPU...), the whole
    /// file is extracted again with the next one instead of marking the item as failed.
    /// </summary>
    public async Task<ExtractionOutcome> ExtractAsync(string videoPath, string outputPath, CancellationToken cancellationToken, IProgress<(ulong current, ulong total)>? progress = null)
    {
        if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath))
        {
            _logger.LogWarning("[Ambilight] Extractor: video file not found: {Path}", videoPath);
            return new ExtractionOutcome(false, null);
        }

        var cfg = Config;
        float fps = await ProbeVideoFps(videoPath, cancellationToken).ConfigureAwait(false);
        float duration = await ProbeVideoDuration(videoPath, cancellationToken).ConfigureAwait(false);
        var source = await ProbeSourceAsync(videoPath, cancellationToken).ConfigureAwait(false);
        string cpuFilters = GetCpuFilters();

        var zones = ComputeLedZones(
            ExtractWidth,
            ExtractHeight,
            (ushort)Math.Max(0, cfg.AmbilightTopLedCount),
            (ushort)Math.Max(0, cfg.AmbilightBottomLedCount),
            (ushort)Math.Max(0, cfg.AmbilightLeftLedCount),
            (ushort)Math.Max(0, cfg.AmbilightRightLedCount)).ToArray();
        if (zones.Length == 0)
        {
            _logger.LogWarning("[Ambilight] Extractor: no LED zones computed – check LED counts.");
            return new ExtractionOutcome(false, null);
        }

        var logic = ExtractionLogicFactory.Create(cfg.AmbilightExtractionMethod);
        var (chains, checkKey) = await SelectChainsAsync(videoPath, source, duration, cpuFilters, logic, zones, cancellationToken).ConfigureAwait(false);

        for (int i = 0; i < chains.Count; i++)
        {
            var chain = chains[i];
            var watch = Stopwatch.StartNew();
            var (ok, error, frames) = await ExtractWithChainAsync(chain, cpuFilters, fps, duration, videoPath, outputPath, cancellationToken, progress).ConfigureAwait(false);
            watch.Stop();
            if (ok)
            {
                double speed = watch.Elapsed.TotalSeconds > 0 ? frames / watch.Elapsed.TotalSeconds : 0;
                _logger.LogInformation("[Ambilight] Extractor: extracted {Path} with {Chain} ({Frames} frames, {Speed:F0} fps)", videoPath, chain.Label, frames, speed);

                // Short files are dominated by process start-up and would skew the estimates.
                if (frames >= 5000)
                {
                    _checks.RecordMeasuredSpeed(checkKey, chain, speed);
                }

                return new ExtractionOutcome(true, chain.Label);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // A chain that passed its trial can still fail on a later part of a file: mark it as failed
            // for this kind of video so that the next decision skips it.
            _checks.MarkFailed(checkKey, chain, error);

            if (i + 1 < chains.Count)
            {
                _logger.LogWarning("[Ambilight] Extractor: {Chain} failed for {Path} ({Error}); retrying with {Next}", chain.Label, videoPath, error, chains[i + 1].Label);
            }
            else
            {
                _logger.LogWarning("[Ambilight] Extractor: {Chain} failed for {Path} ({Error}); no other extraction method left", chain.Label, videoPath, error);
            }
        }

        return new ExtractionOutcome(false, null);
    }

    private async Task<(bool Ok, string? Error, ulong Frames)> ExtractWithChainAsync(
        ExtractionChain chain,
        string cpuFilters,
        float fps,
        float duration,
        string videoPath,
        string outputPath,
        CancellationToken cancellationToken,
        IProgress<(ulong current, ulong total)>? progress)
    {
        Process? ffmpegProcess = null;
        try
        {
            var cfg = Config;
            ulong estimatedFrames = (ulong)(duration * fps);
            
            if (cfg.Debug)
            {
                _logger.LogInformation("[Ambilight] Extractor: video FPS: {Fps:F3}, duration: {Duration:F1}s, estimated frames: {Frames}", fps, duration, estimatedFrames);
            }

            // Prepare header values
            ushort topCount = (ushort)Math.Max(0, cfg.AmbilightTopLedCount);
            ushort bottomCount = (ushort)Math.Max(0, cfg.AmbilightBottomLedCount);
            ushort leftCount = (ushort)Math.Max(0, cfg.AmbilightLeftLedCount);
            ushort rightCount = (ushort)Math.Max(0, cfg.AmbilightRightLedCount);
            int bytesPerLed = 3;
            var zones = ComputeLedZones(ExtractWidth, ExtractHeight, topCount, bottomCount, leftCount, rightCount);
            int ledsPerFrame = zones.Count;
            if (ledsPerFrame == 0)
            {
                _logger.LogWarning("[Ambilight] Extractor: no LED zones computed – check LED counts.");
                return (false, "no LED zones", 0);
            }

            // Select the per-zone color algorithm chosen in the plugin configuration.
            var extractionLogic = ExtractionLogicFactory.Create(cfg.AmbilightExtractionMethod);
            if (cfg.Debug)
            {
                _logger.LogInformation("[Ambilight] Extractor: using extraction logic {Logic}", extractionLogic.GetType().Name);
            }

            var ffmpegArgs = FfmpegCommandBuilder.BuildArguments(chain, videoPath, ExtractWidth, ExtractHeight, cpuFilters);

            // Start ffmpeg to produce a scaled RGB24 raw video stream.
            Process ffmpeg;
            Task<string> stderrTask;
            try
            {
                if (cfg.Debug)
                {
                    _logger.LogInformation("[Ambilight] Extractor: starting ffmpeg ({Chain}) for {Path}", chain.Label, videoPath);
                    _logger.LogInformation("[Ambilight] Extractor: ffmpeg args: {Args}", string.Join(' ', ffmpegArgs));
                }

                ffmpeg = FfmpegProcess.Start(_ffmpegPath, ffmpegArgs, Path.GetDirectoryName(videoPath));
                ffmpegProcess = ffmpeg;

                // Capture stderr asynchronously for error reporting
                stderrTask = ffmpeg.StandardError.ReadToEndAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Ambilight] Extractor: failed to start ffmpeg. Ensure ffmpeg is installed and in PATH.");
                return (false, "ffmpeg could not be started", 0);
            }

            // Never leave ffmpeg running behind a cancelled extraction (see also the finally block).
            using var killOnCancel = cancellationToken.Register(() => FfmpegProcess.KillQuietly(ffmpeg));

            var stdout = ffmpeg.StandardOutput.BaseStream;
            int frameSize = ExtractWidth * ExtractHeight * 3; // rgb24
            var frameBuffer = new byte[frameSize];

            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            // Write AMb3 header with placeholder index_offset (backpatched later)
            uint headerFlags = Amb3Format.FlagCompression;
            Amb3Format.WriteHeader(
                writer,
                flags: headerFlags,
                durationUs: (ulong)(duration * 1_000_000.0),
                totalFrames: estimatedFrames,
                fps: fps,
                topLeds: topCount,
                bottomLeds: bottomCount,
                leftLeds: leftCount,
                rightLeds: rightCount,
                colorFormat: Amb3Format.ColorFormatRgb,
                compression: Amb3Format.CompressionDeflate,
                qualityLevel: Amb3Format.QualityHigh,
                indexOffset: 0, // backpatched after index is written
                chunkCount: 0, // backpatched after all chunks written
                extractionLogic: ExtractionLogicFactory.ToFormatCode(cfg.AmbilightExtractionMethod));

            ulong frameIndex = 0;
            var zoning = zones.ToArray();
            var zoneColors = new byte[ledsPerFrame * bytesPerLed];
            int ledsBytes = ledsPerFrame * bytesPerLed;
            int chapterSize = cfg.Amb3ChapterSizeFrames > 0 ? cfg.Amb3ChapterSizeFrames : Amb3Format.DefaultChapterFrames;
            int deltaThreshold = cfg.Amb3DeltaThreshold > 0 ? cfg.Amb3DeltaThreshold : 10;
            bool deltaFallback = cfg.Amb3DeltaFallbackToKeyframe;
            int sceneChangeThreshold = cfg.Amb3SceneChangeThreshold; // % of LEDs that must change to trigger scene cut

            // Chapter buffer: list of LED frame byte arrays
            var chapterFrames = new List<byte[]>();
            var chapterTimestamps = new List<ulong>();
            var chunkOffsets = new List<(ulong timestampUs, ulong fileOffset, uint chunkIndex)>();
            uint chunkIndex = 0;
            byte[]? lastKeyframeData = null;
            byte[]? lastFrameColors = null; // for scene change detection

            // Helpers for compressing chapter data
            byte[] CompressData(byte[] raw)
            {
                using var compressed = new MemoryStream();
                using (var deflate = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                {
                    deflate.Write(raw, 0, raw.Length);
                }
                return compressed.ToArray();
            }

            void FlushChapter()
            {
                if (chapterFrames.Count == 0) return;

                // Decide chapter type: keyframe or delta
                bool useDelta = lastKeyframeData != null && chapterFrames.Count > 0;
                if (useDelta && deltaFallback)
                {
                    // Check how many LEDs changed across all frames vs keyframe
                    int totalChanged = 0;
                    foreach (var frame in chapterFrames)
                    {
                        totalChanged += Amb3Format.CountChangedLeds(lastKeyframeData, frame, bytesPerLed, deltaThreshold);
                    }
                    int avgChanged = totalChanged / chapterFrames.Count;
                    // If >50% of LEDs changed on average, fall back to keyframe
                    if (avgChanged > ledsPerFrame / 2)
                        useDelta = false;
                }

                // Serialize chapter frame data
                byte[] chapterData;
                byte chunkType;
                byte brightnessAvg = Amb3Format.ComputeAverageBrightness(chapterFrames[0]);

                if (useDelta)
                {
                    chunkType = Amb3Format.ChunkTypeDelta;
                    using var chMs = new MemoryStream();
                    using var chW = new BinaryWriter(chMs);
                    foreach (var frame in chapterFrames)
                    {
                        chW.Write(chapterTimestamps[chapterFrames.IndexOf(frame)]);
                        var delta = Amb3Format.EncodeDelta(lastKeyframeData!, frame, bytesPerLed, deltaThreshold);
                        chW.Write(delta);
                    }
                    chapterData = chMs.ToArray();
                }
                else
                {
                    chunkType = Amb3Format.ChunkTypeKeyframe;
                    // Apply RLE dedup: group consecutive identical frames
                    using var chMs = new MemoryStream();
                    using var chW = new BinaryWriter(chMs);
                    int i = 0;
                    while (i < chapterFrames.Count)
                    {
                        int runLength = 1;
                        while (i + runLength < chapterFrames.Count &&
                               Amb3Format.FramesEqual(chapterFrames[i], chapterFrames[i + runLength]))
                        {
                            runLength++;
                        }

                        chW.Write(chapterTimestamps[i]);
                        chW.Write(chapterFrames[i]);
                        chW.Write(runLength); // RLE repeat count (always written for uniformity)

                        i += runLength;
                    }
                    chapterData = chMs.ToArray();
                    lastKeyframeData = chapterFrames[^1]; // last frame becomes reference for next delta
                }

                // Compress chapter data
                byte[] compressedData = CompressData(chapterData);

                // Write chunk
                ulong chunkTimestamp = chapterTimestamps[0];
                chunkOffsets.Add((chunkTimestamp, (ulong)ms.Position, chunkIndex));

                Amb3Format.WriteChunkHeader(
                    writer,
                    timestampUs: chunkTimestamp,
                    chunkType: chunkType,
                    compressedSize: (uint)compressedData.Length,
                    uncompressedSize: (uint)chapterData.Length,
                    frameCount: (ushort)chapterFrames.Count,
                    brightnessAvg: brightnessAvg,
                    flags: 0,
                    checksum: 0);

                writer.Write(compressedData);
                chunkIndex++;

                chapterFrames.Clear();
                chapterTimestamps.Clear();
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                int readTotal = 0;
                while (readTotal < frameSize)
                {
                    int n = await stdout.ReadAsync(frameBuffer, readTotal, frameSize - readTotal, cancellationToken).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        readTotal = 0;
                        break; // EOF
                    }
                    readTotal += n;
                }

                if (readTotal == 0)
                {
                    break; // no more frames
                }

                ulong tsUs = (ulong)(frameIndex * 1_000_000.0 / fps);

                // Compute colors for each zone
                extractionLogic.ComputeFrameColors(frameBuffer, ExtractWidth, ExtractHeight, zoning, zoneColors);

                // Copy zone colors ( BinaryWriter writes from the array reference,
                // and we reuse zoneColors, so we need our own copy per frame)
                var frameCopy = new byte[ledsBytes];
                Buffer.BlockCopy(zoneColors, 0, frameCopy, 0, ledsBytes);

                // Scene change detection: if >threshold% of LEDs changed vs previous frame, flush chapter
                if (sceneChangeThreshold > 0 && lastFrameColors != null && chapterFrames.Count > 0)
                {
                    int changedLeds = Amb3Format.CountChangedLeds(lastFrameColors, frameCopy, bytesPerLed, deltaThreshold);
                    int sceneChangePercent = (changedLeds * 100) / ledsPerFrame;
                    if (sceneChangePercent >= sceneChangeThreshold)
                    {
                        FlushChapter();
                        lastKeyframeData = null; // force next chapter to be a keyframe
                    }
                }

                chapterFrames.Add(frameCopy);
                chapterTimestamps.Add(tsUs);
                lastFrameColors = frameCopy;

                // Flush chapter when buffer is full
                if (chapterFrames.Count >= chapterSize)
                {
                    FlushChapter();
                }

                frameIndex++;

                if (progress != null && frameIndex % 200 == 0)
                {
                    progress.Report((frameIndex, estimatedFrames));
                }

                if (cfg.Debug && frameIndex % 200 == 0)
                {
                    _logger.LogInformation("[Ambilight] Extractor: processed {Frames} frames for {Path}", frameIndex, videoPath);
                }
            }

            // Flush remaining frames in the last chapter
            cancellationToken.ThrowIfCancellationRequested();
            FlushChapter();

            await ffmpeg.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            string stderrOutput = string.Empty;
            try
            {
                stderrOutput = await stderrTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore errors reading stderr
            }

            if (frameIndex == 0)
            {
                if (!string.IsNullOrWhiteSpace(stderrOutput))
                {
                    _logger.LogWarning("[Ambilight] Extractor: no frames decoded for {Path} with {Chain}. ffmpeg stderr: {Error}", videoPath, chain.Label, stderrOutput);
                }
                else
                {
                    _logger.LogWarning("[Ambilight] Extractor: no frames decoded for {Path} with {Chain}", videoPath, chain.Label);
                }

                return (false, LastLine(stderrOutput) ?? "no frames decoded", 0);
            }

            if (ffmpeg.ExitCode != 0)
            {
                // ffmpeg stopped early: a truncated file would leave the LEDs frozen for the rest of the
                // film. Only an error at the very end (e.g. a damaged last packet) is tolerated.
                if (estimatedFrames == 0 || frameIndex < estimatedFrames * 0.98)
                {
                    return (false, $"ffmpeg exited with code {ffmpeg.ExitCode} after {frameIndex} of ~{estimatedFrames} frames: {LastLine(stderrOutput)}", 0);
                }

                _logger.LogWarning("[Ambilight] Extractor: ffmpeg exited with code {Code} at the end of {Path} ({Frames}/{Estimated} frames); keeping the result. {Error}", ffmpeg.ExitCode, videoPath, frameIndex, estimatedFrames, LastLine(stderrOutput));
            }

            // Write seeking index at end of file
            ulong indexOffset = (ulong)ms.Position;
            Amb3Format.WriteIndex(writer, chunkOffsets.ToArray());

            // Backpatch header: index_offset and chunk_count
            Amb3Format.BackpatchHeaderIndexOffset(ms, indexOffset);
            // chunk_count is at offset 49: magic(4) + version(1) + flags(4) + duration(8) + frames(8) + fps(4) + leds(8) + color_fmt(1) + compression(1) + quality(1) + colorspace(1) + index_offset(8) = 49
            long chunkCountPos = 49;
            var savedPos = ms.Position;
            ms.Seek(chunkCountPos, SeekOrigin.Begin);
            writer.Write(chunkIndex);
            ms.Seek(savedPos, SeekOrigin.Begin);

            // Atomic write to target path
            var outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            var tempPath = outputPath + ".tmp";
            await File.WriteAllBytesAsync(tempPath, ms.ToArray(), cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, outputPath, overwrite: true);

            progress?.Report((frameIndex, estimatedFrames));

            long fileSize = 0;
            try
            {
                var fi = new FileInfo(outputPath);
                if (fi.Exists)
                {
                    fileSize = fi.Length;
                }
            }
            catch
            {
                // ignore size errors
            }

            if (cfg.Debug)
            {
                _logger.LogInformation("[Ambilight] Extractor: wrote AMb3 file {Output} with {Frames} frames in {Chunks} chunks", outputPath, frameIndex, chunkIndex);
            }
            if (cfg.Debug)
            {
                _logger.LogInformation("[Ambilight] Extractor: final file {Output} size {SizeBytes} bytes (~{SizeMb:F2} MB)",
                    outputPath,
                    fileSize,
                    fileSize / 1024.0 / 1024.0);
            }
            return (true, null, frameIndex);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "[Ambilight] Extractor: exception extracting {Path} with {Chain}", videoPath, chain.Label);
            return (false, ex.Message, 0);
        }
        finally
        {
            if (ffmpegProcess != null)
            {
                FfmpegProcess.KillQuietly(ffmpegProcess);
                ffmpegProcess.Dispose();
            }
        }
    }

    private static List<(int x1, int y1, int x2, int y2)> ComputeLedZones(int width, int height, ushort top, ushort bottom, ushort left, ushort right)
    {
        int w = width;
        int h = height;

        double topSpacing = top > 0 ? (double)w / top : w;
        double bottomSpacing = bottom > 0 ? (double)w / bottom : w;
        double leftSpacing = left > 0 ? (double)h / left : h;
        double rightSpacing = right > 0 ? (double)h / right : h;

        int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        int topH = Clamp((int)Math.Round(topSpacing * 2.0), 12, (int)(h * 0.12));
        int bottomH = Clamp((int)Math.Round(bottomSpacing * 2.0), 12, (int)(h * 0.12));
        int leftW = Clamp((int)Math.Round(leftSpacing * 2.0), 12, (int)(w * 0.12));
        int rightW = Clamp((int)Math.Round(rightSpacing * 2.0), 12, (int)(w * 0.12));

        var zones = new List<(int, int, int, int)>();

        // Top: left → right
        for (int i = 0; i < top; i++)
        {
            int x1 = (int)(i * w / (double)top);
            int x2 = (int)((i + 1) * w / (double)top);
            zones.Add((x1, 0, x2, topH));
        }

        // Right: top → bottom
        for (int i = 0; i < right; i++)
        {
            int y1 = (int)(i * h / (double)right);
            int y2 = (int)((i + 1) * h / (double)right);
            zones.Add((w - rightW, y1, w, y2));
        }

        // Bottom: right → left
        for (int i = 0; i < bottom; i++)
        {
            int x2 = (int)(w - i * w / (double)bottom);
            int x1 = (int)(w - (i + 1) * w / (double)bottom);
            zones.Add((x1, h - bottomH, x2, h));
        }

        // Left: bottom → top
        for (int i = 0; i < left; i++)
        {
            int y2 = (int)(h - i * h / (double)left);
            int y1 = (int)(h - (i + 1) * h / (double)left);
            zones.Add((0, y1, leftW, y2));
        }

        return zones;
    }
}

