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

/// <summary>
/// Groups videos into kinds that get the same extraction chain, and estimates extraction times from
/// the speeds measured by the hardware check. Pure logic, unit-tested.
/// </summary>
public static class ExtractionEstimator
{
    /// <summary>
    /// Covers the work not timed by the trial (pipe, AMb3 encoding, scene detection). First estimates
    /// are within about 10% of measured extractions; the speed of each real extraction is then
    /// recorded and replaces the estimate (see <see cref="HardwareCheckEntry.MeasuredFramesPerSecond"/>).
    /// </summary>
    public const double PipelineEfficiency = 0.9;

    /// <summary>
    /// Resolution class from the picture width (height only when the width is unknown): films are
    /// often cropped to a wide aspect ratio, so a 4K film can be 3840x1600 and a 1080p one 1920x800.
    /// </summary>
    public static string ResolutionClass(int width, int height)
    {
        if (width > 0)
        {
            return width switch
            {
                >= 3000 => "uhd",
                >= 1700 => "fhd",
                >= 1100 => "hd",
                _ => "sd",
            };
        }

        return height switch
        {
            >= 1500 => "uhd",
            >= 900 => "fhd",
            >= 650 => "hd",
            > 0 => "sd",
            _ => "unknown",
        };
    }

    /// <summary>
    /// Kind of a video: sources of the same kind are extracted with the same chain at about the same
    /// speed. HDR is part of it because HDR sources are tone mapped, which costs CPU time.
    /// </summary>
    public static string Kind(string? codec, string? pixelFormat, int width, int height, bool hdr)
        => $"{(codec ?? string.Empty).ToLowerInvariant()}|{(pixelFormat ?? string.Empty).ToLowerInvariant()}|{ResolutionClass(width, height)}|{(hdr ? "hdr" : "sdr")}";

    /// <summary>True for an HDR transfer function as reported by ffprobe (PQ for HDR10/HDR10+/Dolby Vision 8.1, or HLG).</summary>
    public static bool IsHdrTransfer(string? colorTransfer)
        => colorTransfer?.Trim().ToLowerInvariant() is "smpte2084" or "arib-std-b67";

    /// <summary>
    /// Frames per second of a whole extraction, given ffmpeg's measured rate for the chain and the
    /// measured time to compute the LED colors of one frame. With a GPU chain, ffmpeg keeps decoding
    /// while the plugin computes colors, so the slower of the two sets the pace; with the CPU chain,
    /// both compete for the processor and their costs add up.
    /// </summary>
    public static double EffectiveFramesPerSecond(double ffmpegFramesPerSecond, double computeMsPerFrame, bool cpuDecode)
    {
        if (ffmpegFramesPerSecond <= 0)
        {
            return 0;
        }

        double decode = 1.0 / ffmpegFramesPerSecond;
        double compute = Math.Max(0, computeMsPerFrame) / 1000.0;
        double perFrame = cpuDecode ? decode + compute : Math.Max(decode, compute);
        return PipelineEfficiency / perFrame;
    }

    /// <summary>The most recent measurements for this kind of video and extraction logic, if any.</summary>
    public static HardwareCheckEntry? FindEntry(IEnumerable<HardwareCheckEntry> entries, string? extractionMethod, string kind)
    {
        var method = extractionMethod ?? string.Empty;
        return entries
            .Where(e => e.ExtractionMethod == method && e.Kind == kind)
            .OrderByDescending(e => e.CheckedAt)
            .FirstOrDefault();
    }

    /// <summary>
    /// Expected whole-extraction speed with a setting: the chain the setting would use, its speed on the
    /// last real extraction if any, else the estimate from its trial. 0 (and no chain) when unknown.
    /// </summary>
    public static (double FramesPerSecond, ExtractionChain? Chain, bool Measured) ExpectedSpeed(HardwareCheckEntry? entry, string? setting, bool allowCpuFallback)
    {
        if (entry == null)
        {
            return (0, null, false);
        }

        var chain = entry.Decide(setting, allowCpuFallback).FirstOrDefault();
        var trial = chain == null ? null : entry.Trials.FirstOrDefault(t => t.Chain.Equals(chain) && t.Ok);
        if (trial == null)
        {
            return (0, chain, false);
        }

        if (trial.MeasuredFramesPerSecond > 0)
        {
            return (trial.MeasuredFramesPerSecond, chain, true);
        }

        return (EffectiveFramesPerSecond(trial.FramesPerSecond, entry.ComputeMsPerFrame, chain!.Tier == ChainTier.Cpu), chain, false);
    }

    /// <summary>Estimated extraction time in seconds, or null when the speed is unknown.</summary>
    public static double? EstimateSeconds(double speedFramesPerSecond, double durationSeconds, double framesPerSecond)
    {
        if (speedFramesPerSecond <= 0 || durationSeconds <= 0)
        {
            return null;
        }

        double fps = framesPerSecond > 0 ? framesPerSecond : 24000.0 / 1001.0;
        return durationSeconds * fps / speedFramesPerSecond;
    }
}
