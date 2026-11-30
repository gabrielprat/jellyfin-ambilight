// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using Jellyfin.Plugin.Ambilight.Services.Ffmpeg;
using Xunit;

namespace Jellyfin.Plugin.Ambilight.Tests;

public class MediaInfoReaderTests
{
    // Stand-ins with the same member names as Jellyfin's MediaStream / IMediaSourceManager, but other
    // types (as between Jellyfin 10.10 and 10.11): the reader must not depend on compiled signatures.
    public enum FakeStreamType { Audio, Video, Subtitle }

    public enum FakeRange { Unknown, SDR, HDR }

    public sealed class FakeStream
    {
        public FakeStreamType Type { get; set; }
        public int Index { get; set; }
        public string? Codec { get; set; }
        public string? PixelFormat { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public float? RealFrameRate { get; set; }
        public float? AverageFrameRate { get; set; }
        public FakeRange VideoRange { get; set; }
    }

    public sealed class FakeManager
    {
        private readonly IReadOnlyList<FakeStream> _streams;

        public FakeManager(params FakeStream[] streams) => _streams = streams;

        public IReadOnlyList<FakeStream> GetMediaStreams(Guid itemId) => _streams;
    }

    [Fact]
    public void ReadsTheMainVideoStreamAndSkipsCoverArt()
    {
        var manager = new FakeManager(
            new FakeStream { Type = FakeStreamType.Audio, Index = 0, Codec = "eac3" },
            new FakeStream { Type = FakeStreamType.Video, Index = 3, Codec = "mjpeg", Height = 600 },
            new FakeStream { Type = FakeStreamType.Video, Index = 1, Codec = "HEVC", PixelFormat = "yuv420p10le", Width = 3840, Height = 1606, RealFrameRate = 23.976f, VideoRange = FakeRange.HDR });

        var video = MediaInfoReader.GetMainVideoStream(manager, Guid.NewGuid());

        Assert.NotNull(video);
        Assert.Equal("hevc", video!.Codec);
        Assert.Equal(1606, video.Height);
        Assert.True(video.Hdr);
        Assert.Equal(23.976, video.FramesPerSecond, 3);
        Assert.Equal(3840, video.Width);
        Assert.Equal(ExtractionEstimator.Kind("hevc", "yuv420p10le", 3840, 2160, true), video.Kind);
    }

    [Fact]
    public void FallsBackToAverageFrameRateAndSdr()
    {
        var manager = new FakeManager(new FakeStream { Type = FakeStreamType.Video, Codec = "h264", PixelFormat = "yuv420p", Height = 1080, AverageFrameRate = 25f, VideoRange = FakeRange.SDR });
        var video = MediaInfoReader.GetMainVideoStream(manager, Guid.NewGuid());
        Assert.Equal(25, video!.FramesPerSecond, 3);
        Assert.False(video.Hdr);
    }

    [Fact]
    public void ReturnsNullWithoutVideoOrWithoutTheMethod()
    {
        Assert.Null(MediaInfoReader.GetMainVideoStream(new FakeManager(new FakeStream { Type = FakeStreamType.Audio, Codec = "aac" }), Guid.NewGuid()));
        Assert.Null(MediaInfoReader.GetMainVideoStream(new object(), Guid.NewGuid()));
        Assert.Null(MediaInfoReader.GetMainVideoStream(null, Guid.NewGuid()));
    }
}
