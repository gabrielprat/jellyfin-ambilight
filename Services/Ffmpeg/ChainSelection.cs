// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Ambilight.Services.Ffmpeg;

/// <summary>Outcome of a short trial extraction with one chain.</summary>
/// <param name="Chain">The chain that was tried.</param>
/// <param name="Ok">ffmpeg exited cleanly and produced frames.</param>
/// <param name="FramesPerSecond">Throughput measured after the first frame (startup excluded).</param>
/// <param name="MeanAbsDiff">Mean absolute difference of the LED colors versus the CPU reference (0-255 scale), or null if not compared.</param>
/// <param name="Error">Short reason when <paramref name="Ok"/> is false.</param>
/// <param name="FrameShift">Frames by which the chain's output is out of step with the CPU reference (0 = aligned).
/// A shifted chain dropped or added frames: since LED timestamps come from the frame index, the whole extraction
/// would be early or late.</param>
public sealed record ChainTrial(ExtractionChain Chain, bool Ok, double FramesPerSecond, double? MeanAbsDiff, string? Error = null, int FrameShift = 0);

/// <summary>Decides the order in which chains are used, from trial results. Pure logic, unit-tested.</summary>
public static class ChainSelection
{
    /// <summary>
    /// Above this mean LED color difference versus the CPU reference, a GPU chain is considered broken
    /// (green/black/corrupted frames). Measured differences between working GPU and CPU scalers are
    /// 0.4 to 1.9 on real films.
    /// </summary>
    public const double MaxMeanAbsDiff = 8.0;

    /// <summary>
    /// With "auto", a GPU chain is preferred as long as it reaches this fraction of the CPU throughput,
    /// because it leaves the CPU free for playback and transcoding.
    /// </summary>
    public const double GpuPreferenceRatio = 0.8;

    /// <summary>Largest frame shift looked for when aligning a trial with the CPU reference.</summary>
    public const int MaxFrameShift = 8;

    public static bool IsUsable(ChainTrial trial)
        => trial.Ok && (trial.MeanAbsDiff is null || trial.MeanAbsDiff <= MaxMeanAbsDiff);

    /// <summary>
    /// Orders the candidate chains. Chains that failed their trial are dropped; chains without a trial
    /// are kept in place. With "auto", the fastest usable GPU chain goes first unless the CPU is clearly
    /// faster (decoding a 1080p H.264 file on a many-core CPU can beat a GPU decoder).
    /// </summary>
    public static List<ExtractionChain> Order(string? setting, IReadOnlyList<ExtractionChain> candidates, IReadOnlyCollection<ChainTrial> trials)
    {
        var mode = (setting ?? "auto").Trim().ToLowerInvariant();
        var byChain = new Dictionary<ExtractionChain, ChainTrial>();
        foreach (var t in trials)
        {
            byChain[t.Chain] = t;
        }

        bool Usable(ExtractionChain c) => !byChain.TryGetValue(c, out var t) || IsUsable(t);
        double Fps(ExtractionChain c) => byChain.TryGetValue(c, out var t) ? t.FramesPerSecond : 0;
        bool Shifted(ExtractionChain c) => byChain.TryGetValue(c, out var t) && t.FrameShift != 0;

        var usable = candidates.Where(Usable).ToList();
        if (usable.Count == 0)
        {
            // Nothing passed: keep the user's choice so that the real run reports the real error.
            return candidates.ToList();
        }

        if (mode != "auto")
        {
            return usable;
        }

        var cpu = usable.FirstOrDefault(c => c.Tier == ChainTier.Cpu);
        // GPU chains whose frames are out of step with the CPU come last, after the CPU: they work, but
        // the LEDs would be early or late by the shift.
        var allGpus = usable.Where(c => c.Tier != ChainTier.Cpu).OrderByDescending(Fps).ToList();
        var shifted = allGpus.Where(Shifted).ToList();
        var gpus = allGpus.Where(c => !Shifted(c)).ToList();
        if (gpus.Count == 0)
        {
            var result = cpu != null ? new List<ExtractionChain> { cpu } : new List<ExtractionChain>();
            result.AddRange(shifted);
            return result;
        }

        var best = gpus[0];
        bool cpuMeasured = cpu != null && byChain.ContainsKey(cpu);
        bool gpuFirst = cpu == null || !cpuMeasured || !byChain.ContainsKey(best) || Fps(best) >= GpuPreferenceRatio * Fps(cpu!);

        var ordered = new List<ExtractionChain>();
        if (gpuFirst)
        {
            ordered.AddRange(gpus);
            if (cpu != null)
            {
                ordered.Add(cpu);
            }
        }
        else
        {
            ordered.Add(cpu!);
            ordered.AddRange(gpus);
        }

        ordered.AddRange(shifted);
        return ordered;
    }

    /// <summary>
    /// Short, readable reason for a failed trial. ffmpeg's last line ("Nothing was written into output
    /// file...") is a consequence, not the cause, so the first real error is used, and the common case
    /// of a codec the GPU cannot decode is spelled out.
    /// </summary>
    public static string FailureReason(ExtractionChain chain, string? stderr, int exitCode, int frames)
    {
        var lines = (stderr ?? string.Empty)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("libva info", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (chain.Tier == ChainTier.GpuFull && lines.Any(l => l.Contains("Impossible to convert between the formats", StringComparison.Ordinal)))
        {
            // With -hwaccel_output_format, ffmpeg silently decodes on the CPU when the GPU has no decoder
            // for the codec/profile (e.g. MPEG-4 ASP, H.264 10-bit, WMV, RealVideo on Intel), and the
            // GPU scaler then cannot take those software frames.
            return $"the GPU cannot decode this codec ({chain.Backend.ToUpperInvariant()} has no decoder for it)";
        }

        var cause = lines.FirstOrDefault(l => !l.Contains("Nothing was written into output file", StringComparison.Ordinal)
            && !l.Contains("Terminating thread", StringComparison.Ordinal)
            && !l.Contains("Task finished with error code", StringComparison.Ordinal))
            ?? lines.LastOrDefault();
        if (cause == null)
        {
            return $"exit code {exitCode}, {frames} frames";
        }

        // Drop the "[vf#0:0 @ 0x...]" context prefix.
        if (cause.StartsWith('['))
        {
            var end = cause.IndexOf("] ", StringComparison.Ordinal);
            if (end > 0)
            {
                cause = cause[(end + 2)..];
            }
        }

        return cause.Length > 200 ? cause[..200] : cause;
    }

    /// <summary>
    /// Chains a setting may use, in order, among the chains available on the machine: "none" = CPU;
    /// "auto" = every GPU-full chain then the CPU; a backend = its GPU-full then GPU-decode chains, then
    /// the CPU when <paramref name="allowCpuFallback"/> is set (or when that backend has no chain at all).
    /// </summary>
    public static List<ExtractionChain> CandidatesFor(string? setting, bool allowCpuFallback, IEnumerable<ExtractionChain> available)
    {
        var mode = (setting ?? "auto").Trim().ToLowerInvariant();
        var all = available.ToList();
        var cpu = all.FirstOrDefault(c => c.Tier == ChainTier.Cpu) ?? ExtractionChain.Cpu;
        if (mode == "none")
        {
            return new List<ExtractionChain> { cpu };
        }

        if (mode == "auto")
        {
            var auto = all.Where(c => c.Tier == ChainTier.GpuFull).ToList();
            auto.Add(cpu);
            return auto;
        }

        var result = all.Where(c => c.Backend == mode && c.Tier == ChainTier.GpuFull)
            .Concat(all.Where(c => c.Backend == mode && c.Tier == ChainTier.GpuDecode))
            .ToList();
        if (allowCpuFallback || result.Count == 0)
        {
            result.Add(cpu);
        }

        return result;
    }

    /// <summary>Chains to use, in order, for a setting, from trials of every available chain.</summary>
    public static List<ExtractionChain> Decide(string? setting, bool allowCpuFallback, IReadOnlyCollection<ChainTrial> trials)
        => Order(setting, CandidatesFor(setting, allowCpuFallback, trials.Select(t => t.Chain)), trials);

    /// <summary>
    /// Mean absolute difference between two LED color streams after aligning them: some decoders (QSV after a
    /// seek, or at the start of some files) drop the first frames, so comparing frame i with frame i would
    /// report wrong colors for what is a shift in time. Returns the difference at the best shift within
    /// <paramref name="maxShift"/> frames (other[i + shift] matches reference[i]). A non-zero shift is only
    /// kept when it is clearly better, so that still scenes do not produce a spurious shift.
    /// </summary>
    public static (double Diff, int Shift) AlignedMeanAbsDiff(byte[] reference, byte[] other, int frameBytes, int maxShift = MaxFrameShift)
    {
        if (frameBytes <= 0)
        {
            return (MeanAbsDiff(reference, other), 0);
        }

        int refFrames = reference.Length / frameBytes;
        int otherFrames = other.Length / frameBytes;
        if (refFrames == 0 || otherFrames == 0)
        {
            return (double.PositiveInfinity, 0);
        }

        int minOverlap = Math.Max(1, Math.Min(refFrames, otherFrames) / 2);
        double DiffAt(int shift)
        {
            long sum = 0;
            long count = 0;
            for (int i = 0; i < refFrames; i++)
            {
                int j = i + shift;
                if (j < 0 || j >= otherFrames)
                {
                    continue;
                }

                int a = i * frameBytes;
                int b = j * frameBytes;
                for (int k = 0; k < frameBytes; k++)
                {
                    sum += Math.Abs(reference[a + k] - other[b + k]);
                }

                count += frameBytes;
            }

            return count >= (long)minOverlap * frameBytes ? (double)sum / count : double.PositiveInfinity;
        }

        double atZero = DiffAt(0);
        double best = atZero;
        int bestShift = 0;
        for (int shift = 1; shift <= maxShift; shift++)
        {
            foreach (int s in new[] { shift, -shift })
            {
                double d = DiffAt(s);
                if (d < best)
                {
                    best = d;
                    bestShift = s;
                }
            }
        }

        // Keep the shift only if it explains a real difference (not noise on a still scene).
        if (bestShift != 0 && !(best < atZero * 0.8 && atZero - best > 0.5))
        {
            return (atZero, 0);
        }

        return (best, bestShift);
    }

    /// <summary>Mean absolute difference between two LED color streams of the same layout.</summary>
    public static double MeanAbsDiff(byte[] a, byte[] b)
    {
        int len = Math.Min(a.Length, b.Length);
        if (len == 0)
        {
            return double.PositiveInfinity;
        }

        long sum = 0;
        for (int i = 0; i < len; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }

        return (double)sum / len;
    }
}
