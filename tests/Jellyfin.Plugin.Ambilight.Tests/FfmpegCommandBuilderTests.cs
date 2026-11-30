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

public class FfmpegCommandBuilderTests
{
    private static readonly string[] OneNode = { "/dev/dri/renderD128" };

    // Abridged real outputs of jellyfin-ffmpeg 7.1.4 (Linux).
    private const string HwAccelsOutput = "Hardware acceleration methods:\nvdpau\ncuda\nvaapi\nqsv\ndrm\nopencl\nvulkan\n\n";

    private const string FiltersOutput =
        "Filters:\n" +
        "  T.. = Timeline support\n" +
        "  ... = Supports none\n" +
        " ... hwdownload        V->V       Download a hardware frame to a normal frame\n" +
        " ... scale_cuda        V->V       GPU accelerated video resizer\n" +
        " ... scale_qsv         V->V       Quick Sync Video \"scaling and format conversion\"\n" +
        " ... scale_vaapi       V->V       Scale to/from VAAPI surfaces.\n" +
        " .S. tonemap           V->V       Conversion to/from different dynamic ranges.\n" +
        " ... vpp_qsv           V->V       Quick Sync Video \"VPP\"\n" +
        " .SC zscale            V->V       Apply resizing, colorspace and bit depth conversion.\n" +
        " T.. amix              N->A       Audio mixing.\n";

    private static FfmpegCapabilities LinuxCaps() => FfmpegCapabilities.Parse("ffmpeg version 7.1.4-Jellyfin\nbuilt with", HwAccelsOutput, FiltersOutput);

    [Fact]
    public void Parse_ReadsVersionHwAccelsAndFilters()
    {
        var caps = LinuxCaps();
        Assert.Equal("ffmpeg version 7.1.4-Jellyfin", caps.Version);
        Assert.True(caps.HasHwAccel("vaapi"));
        Assert.True(caps.HasHwAccel("CUDA"));
        Assert.False(caps.HasHwAccel("videotoolbox"));
        Assert.True(caps.HasFilter("scale_vaapi"));
        Assert.True(caps.HasFilter("vpp_qsv"));
        Assert.True(caps.HasFilter("amix"));
        Assert.False(caps.HasFilter("Filters:"));
        Assert.False(caps.HasFilter("="));
    }

    [Fact]
    public void Parse_HandlesWindowsLineEndingsAndMissingOutput()
    {
        var caps = FfmpegCapabilities.Parse("ffmpeg version 7.1.4\r\n", "Hardware acceleration methods:\r\ncuda\r\nd3d11va\r\n", null);
        Assert.Equal("ffmpeg version 7.1.4", caps.Version);
        Assert.True(caps.HasHwAccel("d3d11va"));
        Assert.Empty(caps.Filters);
    }

    [Fact]
    public void None_IsCpuOnly()
    {
        var chains = FfmpegCommandBuilder.BuildCandidates("none", LinuxCaps(), HostOs.Linux, OneNode, false, 320, 180, true);
        Assert.Equal(new[] { ExtractionChain.Cpu }, chains);
    }

    [Fact]
    public void Auto_Linux_TriesEveryGpuFullChainThenCpu()
    {
        var nodes = new[] { "/dev/dri/renderD129", "/dev/dri/renderD128" };
        var chains = FfmpegCommandBuilder.BuildCandidates("auto", LinuxCaps(), HostOs.Linux, nodes, false, 320, 180, false);

        Assert.Equal(
            new[] { "vaapi|GpuFull|/dev/dri/renderD129", "vaapi|GpuFull|/dev/dri/renderD128", "cuda|GpuFull|", "qsv|GpuFull|/dev/dri/renderD129", "qsv|GpuFull|/dev/dri/renderD128", "cpu|Cpu|" },
            chains.Select(c => c.Key));
    }

    [Fact]
    public void Auto_WithoutRenderNodesOrGpuFilters_IsCpuOnly()
    {
        var caps = FfmpegCapabilities.Parse("ffmpeg version 6.0", HwAccelsOutput, " ... zscale            V->V       x\n");
        var chains = FfmpegCommandBuilder.BuildCandidates("auto", caps, HostOs.Linux, Array.Empty<string>(), false, 320, 180, true);
        Assert.Equal(new[] { ExtractionChain.Cpu }, chains);
    }

    [Fact]
    public void Vaapi_FullChainScalesOnGpuAndKeepsTenBitFrames()
    {
        var chains = FfmpegCommandBuilder.BuildCandidates("vaapi", LinuxCaps(), HostOs.Linux, OneNode, true, 320, 180, true);
        Assert.Equal(new[] { ChainTier.GpuFull, ChainTier.GpuDecode, ChainTier.Cpu }, chains.Select(c => c.Tier));

        var full = chains[0];
        Assert.Equal(new[] { "-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128", "-hwaccel_output_format", "vaapi" }, full.InputArgs);
        Assert.Equal(
            "scale_vaapi=w=320:h=180:format=p010,hwdownload,format=p010le,format=rgb24",
            FfmpegCommandBuilder.BuildFilterGraph(full, 320, 180, string.Empty));

        var decode = chains[1];
        Assert.Equal(new[] { "-hwaccel", "vaapi", "-hwaccel_device", "/dev/dri/renderD128" }, decode.InputArgs);
        Assert.Equal("scale=320:180,format=rgb24", FfmpegCommandBuilder.BuildFilterGraph(decode, 320, 180, string.Empty));
    }

    [Fact]
    public void Qsv_InitialisesItsDeviceAndDownloadsFramesExplicitly()
    {
        var chains = FfmpegCommandBuilder.BuildCandidates("qsv", LinuxCaps(), HostOs.Linux, OneNode, false, 320, 180, false);
        Assert.Equal(new[] { ChainTier.GpuFull, ChainTier.GpuDecode }, chains.Select(c => c.Tier));

        var expectedInput = new[]
        {
            "-init_hw_device", "vaapi=va:/dev/dri/renderD128",
            "-init_hw_device", "qsv=qs@va",
            "-filter_hw_device", "qs",
            "-hwaccel", "qsv",
            "-hwaccel_output_format", "qsv",
        };
        Assert.Equal(expectedInput, chains[0].InputArgs);
        Assert.Equal("vpp_qsv=w=320:h=180:format=nv12,hwdownload,format=nv12,format=rgb24", FfmpegCommandBuilder.BuildFilterGraph(chains[0], 320, 180, string.Empty));

        // Issue #8: a bare "-hwaccel qsv" cannot feed the software scaler; the decode-only chain must download first.
        Assert.Equal(expectedInput, chains[1].InputArgs);
        Assert.Equal("hwdownload,format=nv12,scale=320:180,format=rgb24", FfmpegCommandBuilder.BuildFilterGraph(chains[1], 320, 180, string.Empty));
    }

    [Fact]
    public void Qsv_OnWindowsDerivesFromD3D11()
    {
        var caps = FfmpegCapabilities.Parse("v", "Hardware acceleration methods:\nqsv\nd3d11va\n", " ... vpp_qsv           V->V       x\n");
        var full = FfmpegCommandBuilder.BuildCandidates("qsv", caps, HostOs.Windows, Array.Empty<string>(), false, 320, 180, false)[0];
        Assert.Equal(new[] { "-init_hw_device", "d3d11va=dx", "-init_hw_device", "qsv=qs@dx", "-filter_hw_device", "qs", "-hwaccel", "qsv", "-hwaccel_output_format", "qsv" }, full.InputArgs);
    }

    [Fact]
    public void Cuda_WithoutScaleCuda_HasNoFullChain()
    {
        var caps = FfmpegCapabilities.Parse("v", "Hardware acceleration methods:\ncuda\n", string.Empty);
        var chains = FfmpegCommandBuilder.BuildCandidates("cuda", caps, HostOs.Windows, Array.Empty<string>(), false, 320, 180, true);
        Assert.Equal(new[] { "cuda|GpuDecode|", "cpu|Cpu|" }, chains.Select(c => c.Key));
    }

    [Fact]
    public void ExplicitBackendNotAvailable_FallsBackToCpuEvenWithoutFallbackOption()
    {
        var chains = FfmpegCommandBuilder.BuildCandidates("videotoolbox", LinuxCaps(), HostOs.Linux, OneNode, false, 320, 180, false);
        Assert.Equal(new[] { ExtractionChain.Cpu }, chains);
    }

    [Fact]
    public void D3D11va_IsDecodeOnlyAndWindowsOnly()
    {
        var caps = FfmpegCapabilities.Parse("v", "Hardware acceleration methods:\nd3d11va\n", string.Empty);
        var win = FfmpegCommandBuilder.BuildCandidates("d3d11va", caps, HostOs.Windows, Array.Empty<string>(), false, 320, 180, true);
        Assert.Equal(new[] { "d3d11va|GpuDecode|", "cpu|Cpu|" }, win.Select(c => c.Key));

        var linux = FfmpegCommandBuilder.BuildCandidates("d3d11va", caps, HostOs.Linux, OneNode, false, 320, 180, true);
        Assert.Equal(new[] { ExtractionChain.Cpu }, linux);
    }

    [Fact]
    public void CpuFilters_RunOnTheSmallFrameBeforeRgbConversion()
    {
        const string toneMap = ",zscale=t=linear,tonemap=hable";
        var vaapi = FfmpegCommandBuilder.BuildCandidates("vaapi", LinuxCaps(), HostOs.Linux, OneNode, true, 320, 180, true);
        Assert.Equal(
            "scale_vaapi=w=320:h=180:format=p010,hwdownload,format=p010le,zscale=t=linear,tonemap=hable,format=rgb24",
            FfmpegCommandBuilder.BuildFilterGraph(vaapi[0], 320, 180, toneMap));
        Assert.Equal(
            "scale=320:180,zscale=t=linear,tonemap=hable,format=rgb24",
            FfmpegCommandBuilder.BuildFilterGraph(ExtractionChain.Cpu, 320, 180, toneMap));
    }

    [Fact]
    public void BuildArguments_ProducesRawRgbOnStdoutWithOptionalSeekAndFrameLimit()
    {
        var args = FfmpegCommandBuilder.BuildArguments(ExtractionChain.Cpu, "/media/a b'c.mkv", 320, 180, string.Empty, 1234.5, 96);
        Assert.Equal(
            new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin",
                "-ss", "1234.5",
                "-i", "/media/a b'c.mkv",
                "-map", "0:V:0", "-an", "-sn", "-dn",
                "-frames:v", "96",
                "-vf", "scale=320:180,format=rgb24",
                "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1",
            },
            args);

        var full = FfmpegCommandBuilder.BuildArguments(ExtractionChain.Cpu, "/x.mkv", 320, 180, string.Empty);
        Assert.DoesNotContain("-ss", full);
        Assert.DoesNotContain("-frames:v", full);
    }
}
