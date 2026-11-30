// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Jellyfin.Plugin.Ambilight.Services.Ffmpeg;

/// <summary>Operating systems that change which backends make sense.</summary>
public enum HostOs
{
    Linux,
    Windows,
    MacOs,
}

/// <summary>
/// Builds ffmpeg extraction chains and command lines. Pure functions only (no I/O), so that every
/// backend can be unit-tested on any machine.
/// </summary>
public static class FfmpegCommandBuilder
{
    /// <summary>Hardware backends that can exist on an OS, in order of preference.</summary>
    public static IReadOnlyList<string> Backends(HostOs os) => os switch
    {
        HostOs.Windows => new[] { "cuda", "qsv", "d3d11va" },
        HostOs.MacOs => new[] { "videotoolbox" },
        _ => new[] { "vaapi", "cuda", "qsv" },
    };

    /// <summary>
    /// Every chain this ffmpeg could use on this machine: for each backend, the GPU-full chain(s) then
    /// the GPU-decode chain(s), and the CPU chain last. The hardware check measures all of them, whatever
    /// the setting, so that changing the setting needs no new check.
    /// </summary>
    public static List<ExtractionChain> BuildAllCandidates(
        FfmpegCapabilities caps,
        HostOs os,
        IReadOnlyList<string> renderNodes,
        bool highBitDepth,
        int width,
        int height)
    {
        var result = new List<ExtractionChain>();
        foreach (var backend in Backends(os))
        {
            result.AddRange(ChainsFor(backend, ChainTier.GpuFull, caps, os, renderNodes, highBitDepth, width, height));
            result.AddRange(ChainsFor(backend, ChainTier.GpuDecode, caps, os, renderNodes, highBitDepth, width, height));
        }

        result.Add(ExtractionChain.Cpu);
        return result;
    }

    /// <summary>
    /// Chains a hardware-acceleration setting may use, in order, before trials: see
    /// <see cref="ChainSelection.CandidatesFor"/>.
    /// </summary>
    /// <param name="setting">"auto", "none" or a backend name (vaapi, qsv, cuda, videotoolbox, d3d11va).</param>
    /// <param name="caps">Capabilities of the ffmpeg in use.</param>
    /// <param name="os">Host OS.</param>
    /// <param name="renderNodes">DRM render nodes usable for VAAPI/QSV on Linux, preferred first.</param>
    /// <param name="highBitDepth">True for 10/12-bit sources (GPU frames are then kept in P010).</param>
    /// <param name="width">Extraction width.</param>
    /// <param name="height">Extraction height.</param>
    /// <param name="allowCpuFallback">Append the CPU chain for explicit GPU backends.</param>
    public static List<ExtractionChain> BuildCandidates(
        string? setting,
        FfmpegCapabilities caps,
        HostOs os,
        IReadOnlyList<string> renderNodes,
        bool highBitDepth,
        int width,
        int height,
        bool allowCpuFallback)
        => ChainSelection.CandidatesFor(setting, allowCpuFallback, BuildAllCandidates(caps, os, renderNodes, highBitDepth, width, height));

    /// <summary>Chains of one tier for one backend (one per usable device), or none if ffmpeg lacks what it needs.</summary>
    public static IEnumerable<ExtractionChain> ChainsFor(
        string backend,
        ChainTier tier,
        FfmpegCapabilities caps,
        HostOs os,
        IReadOnlyList<string> renderNodes,
        bool highBitDepth,
        int width,
        int height)
    {
        string gpuFormat = highBitDepth ? "p010" : "nv12";
        string swFormat = highBitDepth ? "p010le" : "nv12";
        string w = width.ToString(CultureInfo.InvariantCulture);
        string h = height.ToString(CultureInfo.InvariantCulture);
        string download = $"hwdownload,format={swFormat}";

        switch (backend)
        {
            case "vaapi":
                if (os != HostOs.Linux || !caps.HasHwAccel("vaapi"))
                {
                    yield break;
                }

                foreach (var node in renderNodes)
                {
                    if (tier == ChainTier.GpuFull)
                    {
                        if (caps.HasFilter("scale_vaapi"))
                        {
                            yield return new ExtractionChain("vaapi", tier,
                                new[] { "-hwaccel", "vaapi", "-hwaccel_device", node, "-hwaccel_output_format", "vaapi" },
                                $"scale_vaapi=w={w}:h={h}:format={gpuFormat},{download}", node);
                        }
                    }
                    else
                    {
                        yield return new ExtractionChain("vaapi", tier,
                            new[] { "-hwaccel", "vaapi", "-hwaccel_device", node }, string.Empty, node);
                    }
                }

                break;

            case "cuda":
                if (os == HostOs.MacOs || !caps.HasHwAccel("cuda"))
                {
                    yield break;
                }

                if (tier == ChainTier.GpuFull)
                {
                    if (caps.HasFilter("scale_cuda"))
                    {
                        yield return new ExtractionChain("cuda", tier,
                            new[] { "-hwaccel", "cuda", "-hwaccel_output_format", "cuda" },
                            $"scale_cuda=w={w}:h={h}:format={gpuFormat},{download}");
                    }
                }
                else
                {
                    yield return new ExtractionChain("cuda", tier, new[] { "-hwaccel", "cuda" }, string.Empty);
                }

                break;

            case "qsv":
                if (os == HostOs.MacOs || !caps.HasHwAccel("qsv"))
                {
                    yield break;
                }

                // QSV needs an explicit device and its frames must be downloaded explicitly; a bare
                // "-hwaccel qsv" fails with "Impossible to convert between the formats" (issue #8).
                var qsvScale = caps.HasFilter("vpp_qsv") ? "vpp_qsv" : caps.HasFilter("scale_qsv") ? "scale_qsv" : null;
                var parents = os == HostOs.Windows
                    ? new List<(string init, string? node)> { ("d3d11va=dx", null) }
                    : renderNodes.Select(n => ($"vaapi=va:{n}", (string?)n)).ToList();
                foreach (var (init, node) in parents)
                {
                    var parentName = init.Split('=')[1].Split(':')[0];
                    var input = new[]
                    {
                        "-init_hw_device", init,
                        "-init_hw_device", $"qsv=qs@{parentName}",
                        "-filter_hw_device", "qs",
                        "-hwaccel", "qsv",
                        "-hwaccel_output_format", "qsv",
                    };
                    if (tier == ChainTier.GpuFull)
                    {
                        if (qsvScale != null)
                        {
                            yield return new ExtractionChain("qsv", tier, input, $"{qsvScale}=w={w}:h={h}:format={gpuFormat},{download}", node);
                        }
                    }
                    else
                    {
                        yield return new ExtractionChain("qsv", tier, input, download, node);
                    }
                }

                break;

            case "videotoolbox":
                if (os != HostOs.MacOs || !caps.HasHwAccel("videotoolbox"))
                {
                    yield break;
                }

                if (tier == ChainTier.GpuFull)
                {
                    if (caps.HasFilter("scale_vt"))
                    {
                        yield return new ExtractionChain("videotoolbox", tier,
                            new[] { "-hwaccel", "videotoolbox", "-hwaccel_output_format", "videotoolbox_vld" },
                            $"scale_vt=w={w}:h={h},{download}");
                    }
                }
                else
                {
                    yield return new ExtractionChain("videotoolbox", tier, new[] { "-hwaccel", "videotoolbox" }, string.Empty);
                }

                break;

            case "d3d11va":
                // No GPU scaler reachable from D3D11 frames in current ffmpeg builds: decode only.
                if (os == HostOs.Windows && tier == ChainTier.GpuDecode && caps.HasHwAccel("d3d11va"))
                {
                    yield return new ExtractionChain("d3d11va", tier, new[] { "-hwaccel", "d3d11va" }, string.Empty);
                }

                break;
        }
    }

    /// <summary>
    /// Video filter graph for a chain. <paramref name="cpuFilters"/> (e.g. HDR tone mapping, starting with
    /// a comma) always runs on the small frame, on the CPU, before the conversion to RGB24.
    /// </summary>
    public static string BuildFilterGraph(ExtractionChain chain, int width, int height, string cpuFilters)
    {
        var w = width.ToString(CultureInfo.InvariantCulture);
        var h = height.ToString(CultureInfo.InvariantCulture);
        return chain.Tier switch
        {
            ChainTier.GpuFull => $"{chain.HwFilters}{cpuFilters},format=rgb24",
            _ when string.IsNullOrEmpty(chain.HwFilters) => $"scale={w}:{h}{cpuFilters},format=rgb24",
            _ => $"{chain.HwFilters},scale={w}:{h}{cpuFilters},format=rgb24",
        };
    }

    /// <summary>Full ffmpeg argument list producing raw RGB24 frames on stdout.</summary>
    public static List<string> BuildArguments(
        ExtractionChain chain,
        string videoPath,
        int width,
        int height,
        string cpuFilters,
        double? seekSeconds = null,
        int? maxFrames = null)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        args.AddRange(chain.InputArgs);
        if (seekSeconds is > 0)
        {
            args.Add("-ss");
            args.Add(seekSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-i");
        args.Add(videoPath);
        // "V" (upper case) skips attached pictures such as embedded cover art.
        args.AddRange(new[] { "-map", "0:V:0", "-an", "-sn", "-dn" });
        if (maxFrames is > 0)
        {
            args.Add("-frames:v");
            args.Add(maxFrames.Value.ToString(CultureInfo.InvariantCulture));
        }

        args.Add("-vf");
        args.Add(BuildFilterGraph(chain, width, height, cpuFilters));
        args.AddRange(new[] { "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1" });
        return args;
    }
}
