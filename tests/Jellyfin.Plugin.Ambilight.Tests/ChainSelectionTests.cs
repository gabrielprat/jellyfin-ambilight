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

public class ChainSelectionTests
{
    private static readonly ExtractionChain Vaapi = new("vaapi", ChainTier.GpuFull, new[] { "-hwaccel", "vaapi" }, "scale_vaapi=w=320:h=180", "/dev/dri/renderD128");
    private static readonly ExtractionChain Cuda = new("cuda", ChainTier.GpuFull, new[] { "-hwaccel", "cuda" }, "scale_cuda=w=320:h=180");
    private static readonly ExtractionChain VaapiDecode = new("vaapi", ChainTier.GpuDecode, new[] { "-hwaccel", "vaapi" }, string.Empty, "/dev/dri/renderD128");
    private static readonly ExtractionChain Cpu = ExtractionChain.Cpu;

    private static ChainTrial Ok(ExtractionChain c, double fps, double? diff = 0.5) => new(c, true, fps, c.Tier == ChainTier.Cpu ? null : diff);

    private static ChainTrial Failed(ExtractionChain c) => new(c, false, 0, null, "boom");

    [Fact]
    public void Auto_PrefersTheFastestWorkingGpu()
    {
        var order = ChainSelection.Order("auto", new[] { Vaapi, Cuda, Cpu }, new[] { Ok(Cpu, 214), Ok(Vaapi, 284), Ok(Cuda, 452) });
        Assert.Equal(new[] { Cuda, Vaapi, Cpu }, order);
    }

    [Fact]
    public void Auto_PrefersGpuWhenCloseToCpuThroughput()
    {
        // 180 >= 0.8 * 214: the GPU wins and leaves the CPU free.
        var order = ChainSelection.Order("auto", new[] { Vaapi, Cpu }, new[] { Ok(Cpu, 214), Ok(Vaapi, 180) });
        Assert.Equal(new[] { Vaapi, Cpu }, order);
    }

    [Fact]
    public void Auto_PicksCpuWhenItIsClearlyFaster()
    {
        // Measured on a Ryzen 9 5900X with an RTX 3080, 1080p H.264: CPU 2340 fps, NVDEC 970 fps.
        var order = ChainSelection.Order("auto", new[] { Cuda, Cpu }, new[] { Ok(Cpu, 2340), Ok(Cuda, 970) });
        Assert.Equal(new[] { Cpu, Cuda }, order);
    }

    [Fact]
    public void GpuWithWrongColors_IsRejected()
    {
        var order = ChainSelection.Order("auto", new[] { Vaapi, Cuda, Cpu }, new[] { Ok(Cpu, 200), Ok(Vaapi, 900, diff: 45), Ok(Cuda, 400) });
        Assert.Equal(new[] { Cuda, Cpu }, order);
    }

    [Fact]
    public void FailedTrials_AreDropped()
    {
        var order = ChainSelection.Order("auto", new[] { Vaapi, Cuda, Cpu }, new[] { Ok(Cpu, 200), Failed(Vaapi), Failed(Cuda) });
        Assert.Equal(new[] { Cpu }, order);
    }

    [Fact]
    public void ExplicitBackend_KeepsTheTierOrderAndDropsFailures()
    {
        var order = ChainSelection.Order("vaapi", new[] { Vaapi, VaapiDecode, Cpu }, new[] { Ok(Cpu, 900), Failed(Vaapi), Ok(VaapiDecode, 100) });
        Assert.Equal(new[] { VaapiDecode, Cpu }, order);
    }

    [Fact]
    public void ExplicitBackend_WhenEverythingFails_KeepsTheCandidatesSoTheRealRunReportsTheError()
    {
        var order = ChainSelection.Order("vaapi", new[] { Vaapi, VaapiDecode }, new[] { Failed(Vaapi), Failed(VaapiDecode) });
        Assert.Equal(new[] { Vaapi, VaapiDecode }, order);
    }

    [Fact]
    public void Auto_WhenCpuReferenceFailed_StillUsesWorkingGpu()
    {
        var gpuNoReference = new ChainTrial(Vaapi, true, 300, null);
        var order = ChainSelection.Order("auto", new[] { Vaapi, Cpu }, new[] { Failed(Cpu), gpuNoReference });
        Assert.Equal(new[] { Vaapi }, order);
    }

    private static readonly ExtractionChain Qsv = new("qsv", ChainTier.GpuFull, new[] { "-hwaccel", "qsv" }, "vpp_qsv=w=320:h=180");
    private static readonly ExtractionChain QsvDecode = new("qsv", ChainTier.GpuDecode, new[] { "-hwaccel", "qsv" }, "hwdownload,format=nv12");

    [Fact]
    public void CandidatesFor_PicksTheSettingsChainsAmongEveryMeasuredOne()
    {
        var all = new[] { Vaapi, VaapiDecode, Cuda, Qsv, QsvDecode, Cpu };
        Assert.Equal(new[] { Vaapi, Cuda, Qsv, Cpu }, ChainSelection.CandidatesFor("auto", false, all));
        Assert.Equal(new[] { Cpu }, ChainSelection.CandidatesFor("none", true, all));
        Assert.Equal(new[] { Qsv, QsvDecode, Cpu }, ChainSelection.CandidatesFor("qsv", true, all));
        Assert.Equal(new[] { Qsv, QsvDecode }, ChainSelection.CandidatesFor("qsv", false, all));
        Assert.Equal(new[] { Cpu }, ChainSelection.CandidatesFor("videotoolbox", false, all));
    }

    [Fact]
    public void Decide_SameMeasurementsDifferentSettings()
    {
        var trials = new[] { Ok(Cpu, 60), Ok(Vaapi, 372), Ok(VaapiDecode, 29), Failed(Cuda), Ok(Qsv, 340), Ok(QsvDecode, 30) };
        Assert.Equal(Vaapi, ChainSelection.Decide("auto", true, trials)[0]);
        Assert.Equal(Qsv, ChainSelection.Decide("qsv", true, trials)[0]);
        Assert.Equal(Cpu, ChainSelection.Decide("none", true, trials)[0]);

        // CUDA was measured but failed (no NVIDIA GPU): with fallback, the CPU is used.
        Assert.Equal(new[] { Cpu }, ChainSelection.Decide("cuda", true, trials));
    }

    [Fact]
    public void FailureReason_ExplainsAMissingGpuDecoder()
    {
        // Real stderr of jellyfin-ffmpeg 7.1.4 on an Intel iGPU with an MPEG-4 ASP (DivX) file.
        const string stderr =
            "libva info: VA-API version 1.23.0\n" +
            "Impossible to convert between the formats supported by the filter 'graph -1 input from stream 0:0' and the filter 'auto_scale_1'\n" +
            "[vf#0:0 @ 0x61c80d742580] Error reinitializing filters!\n" +
            "[vf#0:0 @ 0x61c80d742580] Task finished with error code: -38 (Function not implemented)\n" +
            "[out#0/rawvideo @ 0x61c80d741940] Nothing was written into output file, because at least one of its streams received no packets.\n";
        Assert.Equal("the GPU cannot decode this codec (VAAPI has no decoder for it)", ChainSelection.FailureReason(Vaapi, stderr, 218, 0));
    }

    [Fact]
    public void FailureReason_UsesTheFirstRealErrorWithoutItsPrefix()
    {
        const string stderr =
            "[AVHWDeviceContext @ 0x1] No VA display found for device /dev/dri/renderD129.\n" +
            "[out#0/rawvideo @ 0x2] Nothing was written into output file, because at least one of its streams received no packets.\n";
        Assert.Equal("No VA display found for device /dev/dri/renderD129.", ChainSelection.FailureReason(Vaapi, stderr, 1, 0));
        Assert.Equal("exit code 1, 0 frames", ChainSelection.FailureReason(Cpu, string.Empty, 1, 0));
    }

    [Fact]
    public void Auto_PutsAShiftedGpuAfterTheCpu()
    {
        // QSV is the fastest but drops frames: the LEDs would be out of step, so VAAPI then the CPU go first.
        var shiftedQsv = new ChainTrial(Qsv, true, 968, 1.31, null, 3);
        Assert.Equal(new[] { Vaapi, Cpu, Qsv }, ChainSelection.Order("auto", new[] { Vaapi, Qsv, Cpu }, new[] { Ok(Cpu, 217), Ok(Vaapi, 898), shiftedQsv }));
        Assert.Equal(new[] { Cpu, Qsv }, ChainSelection.Order("auto", new[] { Qsv, Cpu }, new[] { Ok(Cpu, 217), shiftedQsv }));
    }

    private static byte[] Frames(params byte[] values)
    {
        // One 3-byte "LED frame" per value, the same value on every byte.
        var result = new byte[values.Length * 3];
        for (int i = 0; i < values.Length; i++)
        {
            result[i * 3] = result[(i * 3) + 1] = result[(i * 3) + 2] = values[i];
        }

        return result;
    }

    [Fact]
    public void AlignedMeanAbsDiff_FindsDroppedFrames()
    {
        var reference = Frames(10, 40, 80, 120, 160, 200, 240, 200, 160, 120);

        // The other chain dropped the first two frames.
        var other = Frames(80, 120, 160, 200, 240, 200, 160, 120);
        var (diff, shift) = ChainSelection.AlignedMeanAbsDiff(reference, other, 3);
        Assert.Equal(0, diff);
        Assert.Equal(-2, shift);
        Assert.True(ChainSelection.MeanAbsDiff(reference, other) > 8);
    }

    [Fact]
    public void AlignedMeanAbsDiff_KeepsZeroOnAStillScene()
    {
        // Constant frames with a little noise: no shift should be reported.
        var reference = Frames(100, 100, 100, 100, 100, 100, 100, 100);
        var other = Frames(101, 100, 100, 101, 101, 100, 101, 100);
        var (_, shift) = ChainSelection.AlignedMeanAbsDiff(reference, other, 3);
        Assert.Equal(0, shift);
    }

    [Fact]
    public void MeanAbsDiff_ComparesOverTheCommonLength()
    {
        Assert.Equal(0, ChainSelection.MeanAbsDiff(new byte[] { 1, 2, 3 }, new byte[] { 1, 2, 3, 99 }));
        Assert.Equal(2, ChainSelection.MeanAbsDiff(new byte[] { 0, 10 }, new byte[] { 2, 8 }));
        Assert.True(double.IsPositiveInfinity(ChainSelection.MeanAbsDiff(Array.Empty<byte>(), new byte[] { 1 })));
    }
}
