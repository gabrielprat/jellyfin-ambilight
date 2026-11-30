// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.Ambilight.Services.Ffmpeg;

/// <summary>Measurement of one chain for one kind of video.</summary>
public sealed class HardwareCheckTrial
{
    public ExtractionChain Chain { get; set; } = ExtractionChain.Cpu;

    /// <summary>Human-readable name of <see cref="Chain"/>.</summary>
    public string Method => Chain.Label;

    public bool Ok { get; set; }

    /// <summary>Worked and gave the same colors as the CPU reference.</summary>
    public bool Usable => ChainSelection.IsUsable(ToChainTrial());

    /// <summary>ffmpeg throughput during the trial.</summary>
    public double FramesPerSecond { get; set; }

    /// <summary>Mean LED color difference with the CPU reference (0-255), null for the CPU itself.</summary>
    public double? ColorDifference { get; set; }

    public string? Error { get; set; }

    /// <summary>Frames by which this chain's output was out of step with the CPU reference (0 = aligned).</summary>
    public int FrameShift { get; set; }

    /// <summary>Frames per second of the last complete extraction made with this chain; 0 if none yet.</summary>
    public double MeasuredFramesPerSecond { get; set; }

    public DateTimeOffset? MeasuredAt { get; set; }

    public ChainTrial ToChainTrial() => new(Chain, Ok, FramesPerSecond, ColorDifference, Error, FrameShift);
}

/// <summary>
/// Measurements of every available chain for one kind of video (codec, pixel format, resolution class,
/// dynamic range), one ffmpeg build and one extraction logic. Which chain is used depends on the
/// hardware acceleration setting and is derived from these measurements (see <see cref="ChainSelection.Decide"/>).
/// </summary>
public sealed class HardwareCheckEntry
{
    /// <summary>Version of the entry format; entries of another version are ignored (checked again).</summary>
    public const int CurrentFormat = 4;

    public int Format { get; set; }

    public string Key { get; set; } = string.Empty;

    /// <summary>Kind of video, see <see cref="ExtractionEstimator.Kind"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Extraction logic used for the timing (it changes the color computation cost).</summary>
    public string ExtractionMethod { get; set; } = string.Empty;

    public string Codec { get; set; } = string.Empty;

    public string PixelFormat { get; set; } = string.Empty;

    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>HDR source (PQ or HLG transfer).</summary>
    public bool Hdr { get; set; }

    public string FfmpegVersion { get; set; } = string.Empty;

    public string? SampleName { get; set; }

    public DateTimeOffset CheckedAt { get; set; }

    public List<HardwareCheckTrial> Trials { get; set; } = new();

    /// <summary>Measured time to compute the LED colors of one frame with the extraction logic.</summary>
    public double ComputeMsPerFrame { get; set; }

    public List<ChainTrial> ChainTrials() => Trials.Select(t => t.ToChainTrial()).ToList();

    /// <summary>Chains to use, in order, with a setting.</summary>
    public List<ExtractionChain> Decide(string? setting, bool allowCpuFallback) => ChainSelection.Decide(setting, allowCpuFallback, ChainTrials());
}

/// <summary>
/// Keeps the measurements of each kind of video, in memory and in <c>hardware-check.json</c> in the
/// ambilight data folder, so that the check does not run again after a restart. Entries carry the
/// ffmpeg path and version in their key, so a new ffmpeg build is checked again automatically.
/// </summary>
public sealed class HardwareCheckStore
{
    private const string FileName = "hardware-check.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly Func<string> _folder;
    private Dictionary<string, HardwareCheckEntry>? _entries;
    private string? _loadedFrom;

    public HardwareCheckStore(Func<string> folder)
    {
        _folder = folder;
    }

    private string FilePath => Path.Combine(_folder(), FileName);

    public HardwareCheckEntry? Get(string key)
    {
        lock (_lock)
        {
            return Load().TryGetValue(key, out var entry) ? entry : null;
        }
    }

    public IReadOnlyList<HardwareCheckEntry> All()
    {
        lock (_lock)
        {
            return Load().Values.OrderByDescending(e => e.CheckedAt).ToList();
        }
    }

    public void Set(HardwareCheckEntry entry)
    {
        lock (_lock)
        {
            entry.Format = HardwareCheckEntry.CurrentFormat;
            Load()[entry.Key] = entry;
            Save();
        }
    }

    /// <summary>Records the speed of a complete extraction made with <paramref name="chain"/>.</summary>
    public void RecordMeasuredSpeed(string key, ExtractionChain chain, double framesPerSecond)
    {
        lock (_lock)
        {
            var trial = Load().TryGetValue(key, out var entry) ? entry.Trials.FirstOrDefault(t => t.Chain.Equals(chain)) : null;
            if (trial != null && framesPerSecond > 0)
            {
                trial.MeasuredFramesPerSecond = Math.Round(framesPerSecond);
                trial.MeasuredAt = DateTimeOffset.UtcNow;
                Save();
            }
        }
    }

    /// <summary>
    /// Marks <paramref name="chain"/> as failed for this kind of video (it passed its trial but failed
    /// on a real extraction), so that the next decision skips it.
    /// </summary>
    public void MarkFailed(string key, ExtractionChain chain, string? reason)
    {
        lock (_lock)
        {
            var trial = Load().TryGetValue(key, out var entry) ? entry.Trials.FirstOrDefault(t => t.Chain.Equals(chain)) : null;
            if (trial != null)
            {
                trial.Ok = false;
                trial.Error = "failed during an extraction: " + (reason ?? "unknown error");
                Save();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Load().Clear();
            Save();
        }
    }

    private Dictionary<string, HardwareCheckEntry> Load()
    {
        var path = FilePath;
        if (_entries != null && _loadedFrom == path)
        {
            return _entries;
        }

        _entries = new Dictionary<string, HardwareCheckEntry>(StringComparer.Ordinal);
        _loadedFrom = path;
        try
        {
            if (File.Exists(path))
            {
                var list = JsonSerializer.Deserialize<List<HardwareCheckEntry>>(File.ReadAllText(path), JsonOptions);
                foreach (var e in list ?? new List<HardwareCheckEntry>())
                {
                    if (!string.IsNullOrEmpty(e.Key) && e.Trials.Count > 0 && e.Format == HardwareCheckEntry.CurrentFormat)
                    {
                        _entries[e.Key] = e;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable file only costs a new check.
        }

        return _entries;
    }

    private void Save()
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries!.Values.ToList(), JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not fatal: the decisions stay in memory until the next restart.
        }
    }
}
