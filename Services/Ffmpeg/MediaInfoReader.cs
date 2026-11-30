// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections;
using System.Linq;

namespace Jellyfin.Plugin.Ambilight.Services.Ffmpeg;

/// <summary>What the estimates and the hardware check need to know about an item's main video stream.</summary>
public sealed record VideoStreamFacts(string Codec, string PixelFormat, int Width, int Height, double FramesPerSecond, bool Hdr)
{
    public string Kind => ExtractionEstimator.Kind(Codec, PixelFormat, Width, Height, Hdr);
}

/// <summary>
/// Reads the main video stream from Jellyfin's media info by name rather than through compiled
/// signatures: the plugin is built against Jellyfin 10.10 but also runs on 10.11, where
/// <c>IMediaSourceManager.GetMediaStreams(Guid)</c> returns another collection type and some enums
/// moved (calling it directly throws <see cref="MissingMethodException"/> there).
/// </summary>
public static class MediaInfoReader
{
    private static readonly string[] CoverArtCodecs = { "mjpeg", "png", "bmp" };

    /// <summary>Main video stream of an item (cover art excluded), or null if unknown.</summary>
    /// <param name="mediaSourceManager">Jellyfin's IMediaSourceManager (any object with a GetMediaStreams(Guid) method).</param>
    /// <param name="itemId">Item id.</param>
    public static VideoStreamFacts? GetMainVideoStream(object? mediaSourceManager, Guid itemId)
    {
        if (mediaSourceManager == null)
        {
            return null;
        }

        try
        {
            var method = mediaSourceManager.GetType().GetMethod("GetMediaStreams", new[] { typeof(Guid) });
            if (method?.Invoke(mediaSourceManager, new object[] { itemId }) is not IEnumerable streams)
            {
                return null;
            }

            return streams.Cast<object?>()
                .Where(s => s != null)
                .Select(s => (Stream: s!, Index: AsInt(Get(s!, "Index")) ?? int.MaxValue))
                .Where(x => string.Equals(Get(x.Stream, "Type")?.ToString(), "Video", StringComparison.OrdinalIgnoreCase))
                .Select(x => (Facts: ToFacts(x.Stream), x.Index))
                .Where(x => x.Facts.Height > 0 && !CoverArtCodecs.Contains(x.Facts.Codec))
                .OrderBy(x => x.Index)
                .Select(x => x.Facts)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static VideoStreamFacts ToFacts(object stream)
    {
        var fps = AsDouble(Get(stream, "RealFrameRate")) ?? AsDouble(Get(stream, "AverageFrameRate")) ?? 0;
        var range = Get(stream, "VideoRange")?.ToString();
        return new VideoStreamFacts(
            (Get(stream, "Codec") as string ?? string.Empty).ToLowerInvariant(),
            (Get(stream, "PixelFormat") as string ?? string.Empty).ToLowerInvariant(),
            AsInt(Get(stream, "Width")) ?? 0,
            AsInt(Get(stream, "Height")) ?? 0,
            fps,
            string.Equals(range, "HDR", StringComparison.OrdinalIgnoreCase));
    }

    private static object? Get(object target, string property)
        => target.GetType().GetProperty(property)?.GetValue(target);

    private static int? AsInt(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        _ => null,
    };

    private static double? AsDouble(object? value) => value switch
    {
        float f when f > 0 => f,
        double d when d > 0 => d,
        _ => null,
    };
}
