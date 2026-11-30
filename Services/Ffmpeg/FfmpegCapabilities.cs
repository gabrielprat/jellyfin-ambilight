// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Ambilight.Services.Ffmpeg;

/// <summary>
/// What a given ffmpeg binary can do: its version, the hardware acceleration methods it was
/// built with and the filters it provides. Detected once per ffmpeg path and cached.
/// </summary>
public sealed class FfmpegCapabilities
{
    private static readonly ConcurrentDictionary<string, FfmpegCapabilities> Cache = new(StringComparer.Ordinal);

    private static readonly Regex FilterLine = new(@"^\s*[A-Z.|]{2,3}\s+(\S+)\s+\S*->\S*", RegexOptions.Compiled);

    public FfmpegCapabilities(string version, IEnumerable<string> hwAccels, IEnumerable<string> filters)
    {
        Version = version;
        HwAccels = new HashSet<string>(hwAccels, StringComparer.OrdinalIgnoreCase);
        Filters = new HashSet<string>(filters, StringComparer.Ordinal);
    }

    /// <summary>First line of <c>ffmpeg -version</c>, used to invalidate cached decisions when ffmpeg changes.</summary>
    public string Version { get; }

    public IReadOnlySet<string> HwAccels { get; }

    public IReadOnlySet<string> Filters { get; }

    /// <summary>Capabilities of an ffmpeg that could not be queried: no hwaccel, no filter known.</summary>
    public static FfmpegCapabilities Unknown { get; } = new("unknown", Array.Empty<string>(), Array.Empty<string>());

    public bool HasHwAccel(string name) => HwAccels.Contains(name);

    public bool HasFilter(string name) => Filters.Contains(name);

    /// <summary>Builds capabilities from the raw outputs of <c>-version</c>, <c>-hwaccels</c> and <c>-filters</c>.</summary>
    public static FfmpegCapabilities Parse(string? versionOutput, string? hwAccelsOutput, string? filtersOutput)
    {
        var version = "unknown";
        if (!string.IsNullOrWhiteSpace(versionOutput))
        {
            version = versionOutput.Split('\n')[0].Trim();
        }

        var hwAccels = new List<string>();
        if (!string.IsNullOrWhiteSpace(hwAccelsOutput))
        {
            bool inList = false;
            foreach (var rawLine in hwAccelsOutput.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith("Hardware acceleration methods", StringComparison.OrdinalIgnoreCase))
                {
                    inList = true;
                    continue;
                }

                if (inList && !line.Contains(' ', StringComparison.Ordinal))
                {
                    hwAccels.Add(line);
                }
            }
        }

        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(filtersOutput))
        {
            foreach (var line in filtersOutput.Split('\n'))
            {
                var m = FilterLine.Match(line);
                if (m.Success)
                {
                    filters.Add(m.Groups[1].Value);
                }
            }
        }

        return new FfmpegCapabilities(version, hwAccels, filters);
    }

    /// <summary>Queries (or returns the cached) capabilities of the ffmpeg at <paramref name="ffmpegPath"/>.</summary>
    public static async Task<FfmpegCapabilities> DetectAsync(string ffmpegPath, CancellationToken cancellationToken)
    {
        if (Cache.TryGetValue(ffmpegPath, out var cached))
        {
            return cached;
        }

        var timeout = TimeSpan.FromSeconds(15);
        var version = await FfmpegProcess.RunForOutputAsync(ffmpegPath, new[] { "-hide_banner", "-version" }, timeout, cancellationToken).ConfigureAwait(false);
        if (version.ExitCode != 0)
        {
            // Do not cache a failure: ffmpeg may be installed later.
            return Unknown;
        }

        var hwAccels = await FfmpegProcess.RunForOutputAsync(ffmpegPath, new[] { "-hide_banner", "-hwaccels" }, timeout, cancellationToken).ConfigureAwait(false);
        var filters = await FfmpegProcess.RunForOutputAsync(ffmpegPath, new[] { "-hide_banner", "-filters" }, timeout, cancellationToken).ConfigureAwait(false);

        var caps = Parse(version.StdOut, hwAccels.StdOut, filters.StdOut);
        Cache[ffmpegPath] = caps;
        return caps;
    }
}
