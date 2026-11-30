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

public class ExtractionEstimatorTests
{
    [Theory]
    [InlineData(3840, 2160, "uhd")]
    [InlineData(3840, 1600, "uhd")] // 4K film cropped to 2.40:1
    [InlineData(1920, 1080, "fhd")]
    [InlineData(1920, 800, "fhd")] // 1080p film cropped to 2.40:1
    [InlineData(1280, 720, "hd")]
    [InlineData(1280, 536, "hd")]
    [InlineData(720, 404, "sd")]
    [InlineData(0, 1606, "uhd")] // width unknown: height only
    [InlineData(0, 1080, "fhd")]
    [InlineData(0, 0, "unknown")]
    public void ResolutionClass_UsesTheWidthSoCroppedFilmsKeepTheirClass(int width, int height, string expected)
        => Assert.Equal(expected, ExtractionEstimator.ResolutionClass(width, height));

    [Fact]
    public void Kind_IsCaseInsensitive()
        => Assert.Equal(ExtractionEstimator.Kind("hevc", "yuv420p10le", 3840, 2160, true), ExtractionEstimator.Kind("HEVC", "YUV420P10LE", 3840, 1600, true));

    [Fact]
    public void Kind_SeparatesHdrFromSdr()
        => Assert.NotEqual(ExtractionEstimator.Kind("hevc", "yuv420p10le", 3840, 2160, true), ExtractionEstimator.Kind("hevc", "yuv420p10le", 3840, 2160, false));

    [Theory]
    [InlineData("smpte2084", true)]
    [InlineData("arib-std-b67", true)]
    [InlineData(" SMPTE2084 ", true)]
    [InlineData("bt709", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsHdrTransfer_RecognisesPqAndHlg(string? transfer, bool expected)
        => Assert.Equal(expected, ExtractionEstimator.IsHdrTransfer(transfer));

    [Theory]
    // Measured pipelines: (ffmpeg fps, compute ms/frame, CPU decode, measured whole-extraction fps).
    [InlineData(306, 1.3, false, 284)] // i3-1315U (2 cores), VAAPI GPU chain, 4K HDR, edge-weighted
    [InlineData(1021, 1.29, false, 695)] // i3-1315U, VAAPI GPU chain, 1080p, edge-weighted
    [InlineData(306, 0.08, false, 311)] // i3-1315U, VAAPI GPU chain, 4K HDR, linear
    [InlineData(470, 0.489, false, 400)] // Ryzen 9 5900X + RTX 3080, CUDA GPU chain, 4K HDR, edge-weighted
    [InlineData(2521, 0.475, true, 950)] // Ryzen 9 5900X, CPU, 1080p H.264, edge-weighted
    public void EffectiveFramesPerSecond_IsWithinFifteenPercentOfMeasuredExtractions(double ffmpegFps, double computeMs, bool cpuDecode, double measured)
    {
        var estimate = ExtractionEstimator.EffectiveFramesPerSecond(ffmpegFps, computeMs, cpuDecode);
        Assert.InRange(estimate, measured * 0.85, measured * 1.15);
    }

    private static readonly ExtractionChain Vaapi = new("vaapi", ChainTier.GpuFull, new[] { "-hwaccel", "vaapi" }, "scale_vaapi=w=320:h=180:format=nv12,hwdownload,format=nv12", "/dev/dri/renderD128");
    private static readonly ExtractionChain VaapiDecode = new("vaapi", ChainTier.GpuDecode, new[] { "-hwaccel", "vaapi" }, string.Empty, "/dev/dri/renderD128");
    private static readonly ExtractionChain Qsv = new("qsv", ChainTier.GpuFull, new[] { "-hwaccel", "qsv" }, "vpp_qsv=w=320:h=180,hwdownload,format=nv12", "/dev/dri/renderD128");

    private static HardwareCheckEntry Entry(string kind = "k", string method = "edge_weighted", DateTimeOffset? at = null) => new()
    {
        Key = "key",
        Kind = kind,
        ExtractionMethod = method,
        CheckedAt = at ?? DateTimeOffset.UtcNow,
        ComputeMsPerFrame = 1.3,
        Trials = new List<HardwareCheckTrial>
        {
            new() { Chain = ExtractionChain.Cpu, Ok = true, FramesPerSecond = 60 },
            new() { Chain = Vaapi, Ok = true, FramesPerSecond = 372, ColorDifference = 1.26 },
            new() { Chain = VaapiDecode, Ok = true, FramesPerSecond = 29, ColorDifference = 0 },
            new() { Chain = Qsv, Ok = true, FramesPerSecond = 340, ColorDifference = 1.3 },
        },
    };

    [Fact]
    public void ExpectedSpeed_FollowsTheSettingWithoutANewCheck()
    {
        var entry = Entry();

        var (auto, autoChain, _) = ExtractionEstimator.ExpectedSpeed(entry, "auto", true);
        Assert.Equal(Vaapi, autoChain);
        Assert.Equal(ExtractionEstimator.EffectiveFramesPerSecond(372, 1.3, false), auto, 6);

        var (qsv, qsvChain, _) = ExtractionEstimator.ExpectedSpeed(entry, "qsv", true);
        Assert.Equal(Qsv, qsvChain);
        Assert.Equal(ExtractionEstimator.EffectiveFramesPerSecond(340, 1.3, false), qsv, 6);

        var (cpu, cpuChain, _) = ExtractionEstimator.ExpectedSpeed(entry, "none", true);
        Assert.Equal(ExtractionChain.Cpu, cpuChain);
        Assert.Equal(ExtractionEstimator.EffectiveFramesPerSecond(60, 1.3, true), cpu, 6);
    }

    [Fact]
    public void ExpectedSpeed_PrefersTheLastRealExtraction()
    {
        var entry = Entry();
        entry.Trials[1].MeasuredFramesPerSecond = 284;
        var (speed, _, measured) = ExtractionEstimator.ExpectedSpeed(entry, "auto", true);
        Assert.Equal(284, speed);
        Assert.True(measured);
    }

    [Fact]
    public void FindEntry_UsesTheMostRecentEntryForTheSameMethodAndKind()
    {
        var older = Entry(at: DateTimeOffset.UtcNow.AddDays(-1));
        var newer = Entry();
        var otherMethod = Entry(method: "linear_light_average");
        var otherKind = Entry(kind: "other");
        Assert.Same(newer, ExtractionEstimator.FindEntry(new[] { older, newer, otherMethod, otherKind }, "edge_weighted", "k"));
    }

    [Fact]
    public void Estimate_ConvertsDurationAndFrameRate()
    {
        // 2 h at 24 fps = 172,800 frames at 400 fps = 432 s.
        Assert.Equal(432, ExtractionEstimator.EstimateSeconds(400, 7200, 24)!.Value, 6);

        // Unknown frame rate: film rate is assumed.
        Assert.Equal(100, ExtractionEstimator.EstimateSeconds(24000.0 / 1001.0, 100, 0)!.Value, 6);
    }

    [Fact]
    public void Estimate_IsUnknownWithoutMeasurement()
    {
        Assert.Null(ExtractionEstimator.FindEntry(Array.Empty<HardwareCheckEntry>(), "edge_weighted", "h264|yuv420p|fhd|sdr"));
        Assert.Equal((0, null, false), ExtractionEstimator.ExpectedSpeed(null, "auto", true));
        Assert.Null(ExtractionEstimator.EstimateSeconds(0, 7200, 24));
    }

    [Fact]
    public void Store_PersistsMeasurementsAcrossInstances()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ambilight-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new HardwareCheckStore(() => folder);
            store.Set(Entry());

            var reloaded = new HardwareCheckStore(() => folder).Get("key");
            Assert.NotNull(reloaded);
            Assert.Equal(new[] { ExtractionChain.Cpu, Vaapi, VaapiDecode, Qsv }, reloaded!.Trials.Select(t => t.Chain));
            Assert.Equal(Vaapi.InputArgs, reloaded.Trials[1].Chain.InputArgs);
            Assert.Equal(new[] { Vaapi, Qsv, ExtractionChain.Cpu }, reloaded.Decide("auto", true));

            store.RecordMeasuredSpeed("key", Vaapi, 270.4);
            Assert.Equal(270, new HardwareCheckStore(() => folder).Get("key")!.Trials[1].MeasuredFramesPerSecond);

            // A chain that fails on a real extraction is skipped by the next decision.
            store.MarkFailed("key", Vaapi, "boom");
            Assert.Equal(new[] { Qsv, ExtractionChain.Cpu }, new HardwareCheckStore(() => folder).Get("key")!.Decide("auto", true));

            // An entry written with an older format is ignored, so that kind is checked again.
            File.WriteAllText(Path.Combine(folder, "hardware-check.json"), File.ReadAllText(Path.Combine(folder, "hardware-check.json")).Replace($"\"Format\": {HardwareCheckEntry.CurrentFormat}", "\"Format\": 2"));
            Assert.Null(new HardwareCheckStore(() => folder).Get("key"));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
