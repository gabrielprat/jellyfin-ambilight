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

/// <summary>Where the decode and the downscale to the extraction size happen.</summary>
public enum ChainTier
{
    /// <summary>Decode and downscale on the GPU; only the small frame is copied back to system memory.</summary>
    GpuFull,

    /// <summary>Decode on the GPU, copy full-size frames back and downscale on the CPU (compatibility fallback).</summary>
    GpuDecode,

    /// <summary>Software decode and downscale.</summary>
    Cpu,
}

/// <summary>
/// One way of turning a video into small RGB24 frames: the ffmpeg input options and the part of the
/// filter graph that runs before the CPU-side filters.
/// </summary>
public sealed record ExtractionChain(string Backend, ChainTier Tier, IReadOnlyList<string> InputArgs, string HwFilters, string? Device = null)
{
    public static ExtractionChain Cpu { get; } = new("cpu", ChainTier.Cpu, Array.Empty<string>(), string.Empty);

    /// <summary>Short human-readable name, shown in logs and on the extraction page.</summary>
    public string Label => Tier switch
    {
        ChainTier.Cpu => "CPU",
        ChainTier.GpuFull => $"{Backend.ToUpperInvariant()} (GPU decode + scale)",
        _ => $"{Backend.ToUpperInvariant()} (GPU decode, CPU scale)",
    };

    /// <summary>Stable identity used in cache keys.</summary>
    public string Key => $"{Backend}|{Tier}|{Device}";

    public override string ToString() => $"{Label} [{string.Join(' ', InputArgs)}] {HwFilters}";

    public bool Equals(ExtractionChain? other) => other is not null && Key == other.Key
        && InputArgs.SequenceEqual(other.InputArgs) && HwFilters == other.HwFilters;

    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);
}
