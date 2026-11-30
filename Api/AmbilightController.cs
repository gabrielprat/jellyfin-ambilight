// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ambilight.Server;
using Jellyfin.Plugin.Ambilight.Services;
using Jellyfin.Plugin.Ambilight.Services.Extraction;
using Jellyfin.Plugin.Ambilight.Tasks;
using Jellyfin.Plugin.Ambilight.Services.Ffmpeg;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Ambilight.Api;

/// <summary>
/// Ambilight API controller for configuration and control.
/// </summary>
[ApiController]
[Route("Ambilight")]
public class AmbilightController : ControllerBase
{
    /// <summary>
    /// Estimated extraction time of an item with the current settings, from the speed measured by the
    /// hardware check for its kind of video (codec, pixel format, resolution). Null when that kind has
    /// not been measured yet or Jellyfin has no stream information for the item.
    /// </summary>
    private static (double? Seconds, string? Method) EstimateExtraction(
        BaseItem item,
        IMediaSourceManager? mediaSources,
        IReadOnlyList<HardwareCheckEntry> checks,
        PluginConfiguration? config)
    {
        if (mediaSources == null || config == null || checks.Count == 0 || item.RunTimeTicks is not long ticks || ticks <= 0)
        {
            return (null, null);
        }

        try
        {
            var video = MediaInfoReader.GetMainVideoStream(mediaSources, item.Id);
            if (video == null)
            {
                return (null, null);
            }

            var entry = ExtractionEstimator.FindEntry(checks, config.AmbilightExtractionMethod, video.Kind);
            var (speed, chain, _) = ExtractionEstimator.ExpectedSpeed(entry, config.HardwareAcceleration, config.AllowCpuFallback);
            var seconds = ExtractionEstimator.EstimateSeconds(speed, TimeSpan.FromTicks(ticks).TotalSeconds, video.FramesPerSecond);
            return (seconds, seconds == null ? null : chain?.Label);
        }
        catch
        {
            return (null, null);
        }
    }

    private IMediaSourceManager? GetMediaSourceManager()
    {
        try
        {
            return HttpContext.RequestServices.GetService<IMediaSourceManager>();
        }
        catch
        {
            return null;
        }
    }

    private ILibraryManager? GetLibraryManager()
    {
        try
        {
            return HttpContext.RequestServices.GetService<ILibraryManager>();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Gets the current plugin configuration.
    /// </summary>
    /// <returns>The plugin configuration.</returns>
    [HttpGet("Configuration")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<PluginConfiguration> GetConfiguration()
    {
        var config = Plugin.Instance?.Configuration;
        if (config == null)
        {
            return NotFound();
        }
        
        return Ok(config);
    }

    /// <summary>
    /// Updates the plugin configuration.
    /// </summary>
    /// <param name="configuration">The new configuration.</param>
    /// <returns>No content.</returns>
    [HttpPost("Configuration")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult UpdateConfiguration([FromBody, Required] PluginConfiguration configuration)
    {
        if (Plugin.Instance == null)
        {
            return NotFound();
        }

        Plugin.Instance.UpdateConfiguration(configuration);
        Plugin.Instance.SaveConfiguration();
        
        return NoContent();
    }

    /// <summary>
    /// Gets ambilight extraction status for multiple items in a single batch request.
    /// </summary>
    /// <param name="itemIds">Array of item IDs (GUIDs).</param>
    /// <returns>Dictionary mapping item IDs to their extraction status.</returns>
    [HttpPost("Status/Batch")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<Dictionary<string, AmbilightStatusResponse>> GetBatchStatus([FromBody] string[] itemIds)
    {
        try
        {
            var libraryManager = GetLibraryManager();
            if (libraryManager == null)
            {
                return BadRequest(new { error = "LibraryManager not available" });
            }

            var config = Plugin.Instance?.Configuration;
            var dataFolder = string.IsNullOrWhiteSpace(config?.AmbilightDataFolder) ? "/data/ambilight" : config!.AmbilightDataFolder.Trim();
            var entryPoint = AmbilightEntryPoint.Instance;
            var results = new Dictionary<string, AmbilightStatusResponse>();
            var mediaSources = GetMediaSourceManager();
            var checks = entryPoint?.ExtractorCore?.GetHardwareChecks() ?? Array.Empty<HardwareCheckEntry>();

            foreach (var itemId in itemIds)
            {
                if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParse(itemId, out var guid))
                {
                    continue; // Skip invalid IDs
                }

                var item = libraryManager.GetItemById(guid);
                if (item == null)
                {
                    continue; // Skip items that don't exist
                }

                var binPath = Path.Combine(dataFolder, guid.ToString("N") + ".bin");
                string? extractionStatus = null;
                int extractionProgress = 0;
                ulong extractionFramesCurrent = 0;
                ulong extractionFramesTotal = 0;
                string? binaryFormat = null;
                string? extractionBackend = null;

                if (entryPoint?.Storage != null)
                {
                    var ambiItem = entryPoint.Storage.GetItem(guid.ToString("N"));
                    if (ambiItem != null)
                    {
                        extractionStatus = ambiItem.ExtractionStatus;
                        extractionProgress = ambiItem.ExtractionProgress;
                        extractionFramesCurrent = ambiItem.ExtractionFramesCurrent;
                        extractionFramesTotal = ambiItem.ExtractionFramesTotal;
                        binaryFormat = ambiItem.BinaryFormat;
                        extractionBackend = ambiItem.ExtractionBackend;
                    }
                }

                // Detect format from magic bytes when metadata doesn't have it
                if (binaryFormat == null && System.IO.File.Exists(binPath))
                {
                    binaryFormat = BinaryFormatDetector.DetectFormat(binPath);
                }

                // Extraction logic is stored in the AMb3 header, so read it from the file.
                string? extractionLogicName = BinaryFormatDetector.DetectExtractionLogic(binPath);

                results[itemId] = new AmbilightStatusResponse
                {
                    ItemId = guid,
                    ItemName = item.Name,
                    HasBinary = System.IO.File.Exists(binPath),
                    BinaryPath = binPath,
                    BinarySize = System.IO.File.Exists(binPath) ? new FileInfo(binPath).Length : 0,
                    ExtractionStatus = extractionStatus,
                    ExtractionProgress = extractionProgress,
                    ExtractionFramesCurrent = extractionFramesCurrent,
                    ExtractionFramesTotal = extractionFramesTotal,
                    BinaryFormat = binaryFormat,
                    ExtractionLogic = extractionLogicName,
                    ExtractionBackend = extractionBackend
                };

                var (estimateSeconds, estimateMethod) = EstimateExtraction(item, mediaSources, checks, config);
                results[itemId].EstimatedExtractionSeconds = estimateSeconds;
                results[itemId].EstimatedExtractionMethod = estimateMethod;
            }

            return Ok(results);
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { 
                error = ex.Message, 
                type = ex.GetType().Name
            });
        }
    }

    /// <summary>
    /// Gets ambilight extraction status for a specific item.
    /// </summary>
    /// <param name="itemId">The item ID (GUID, with or without dashes).</param>
    /// <returns>Extraction status.</returns>
    [HttpGet("Status/{itemId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<AmbilightStatusResponse> GetStatus([FromRoute, Required] string itemId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParse(itemId, out var guid))
            {
                return BadRequest(new { error = "Invalid item ID", itemId });
            }

            var libraryManager = GetLibraryManager();
            if (libraryManager == null)
            {
                return StatusCode(500, new { error = "LibraryManager not available" });
            }

            var item = libraryManager.GetItemById(guid);
            if (item == null)
            {
                return Ok(new AmbilightStatusResponse
                {
                    ItemId = guid,
                    ItemName = null,
                    HasBinary = false,
                    BinaryPath = null,
                    BinarySize = 0
                });
            }

            if (string.IsNullOrEmpty(item.Path))
            {
                return Ok(new AmbilightStatusResponse
                {
                    ItemId = guid,
                    ItemName = item.Name,
                    HasBinary = false,
                    BinaryPath = null,
                    BinarySize = 0
                });
            }

            var config = Plugin.Instance?.Configuration;
            var dataFolder = string.IsNullOrWhiteSpace(config?.AmbilightDataFolder) ? "/data/ambilight" : config!.AmbilightDataFolder.Trim();
            var binPath = Path.Combine(dataFolder, guid.ToString("N") + ".bin");

            // Try to get extraction progress from storage
            var entryPoint = AmbilightEntryPoint.Instance;
            string? extractionStatus = null;
            int extractionProgress = 0;
            ulong extractionFramesCurrent = 0;
            ulong extractionFramesTotal = 0;
            string? binaryFormat = null;
            string? extractionBackend = null;
            
            if (entryPoint?.Storage != null)
            {
                var ambiItem = entryPoint.Storage.GetItem(guid.ToString("N"));
                if (ambiItem != null)
                {
                    extractionStatus = ambiItem.ExtractionStatus;
                    extractionProgress = ambiItem.ExtractionProgress;
                    extractionFramesCurrent = ambiItem.ExtractionFramesCurrent;
                    extractionFramesTotal = ambiItem.ExtractionFramesTotal;
                    binaryFormat = ambiItem.BinaryFormat;
                    extractionBackend = ambiItem.ExtractionBackend;

                    // Debug logging
                    if (extractionStatus == "extracting")
                    {
                        System.Diagnostics.Debug.WriteLine($"[Ambilight] API Status: Item {item.Name} is extracting at {extractionProgress}% ({extractionFramesCurrent}/{extractionFramesTotal})");
                    }
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine($"[Ambilight] API Status: No storage item found for {guid:N}");
                }
            }
            else
            {
                System.Diagnostics.Debug.WriteLine("[Ambilight] API Status: Storage not available");
            }

            // Detect format from magic bytes when metadata doesn't have it
            if (binaryFormat == null && System.IO.File.Exists(binPath))
            {
                binaryFormat = BinaryFormatDetector.DetectFormat(binPath);
            }

            // Extraction logic is stored in the AMb3 header, so read it from the file.
            string? extractionLogicName = BinaryFormatDetector.DetectExtractionLogic(binPath);

            var status = new AmbilightStatusResponse
            {
                ItemId = guid,
                ItemName = item.Name,
                HasBinary = System.IO.File.Exists(binPath),
                BinaryPath = binPath,
                BinarySize = System.IO.File.Exists(binPath) ? new FileInfo(binPath).Length : 0,
                ExtractionStatus = extractionStatus,
                ExtractionProgress = extractionProgress,
                ExtractionFramesCurrent = extractionFramesCurrent,
                ExtractionFramesTotal = extractionFramesTotal,
                BinaryFormat = binaryFormat,
                ExtractionLogic = extractionLogicName,
                ExtractionBackend = extractionBackend
            };

            return Ok(status);
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { 
                error = ex.Message, 
                type = ex.GetType().Name,
                stackTrace = ex.StackTrace 
            });
        }
    }

    /// <summary>
    /// Triggers the scheduled task to extract all pending items.
    /// </summary>
    /// <returns>Result with task status.</returns>
    [HttpPost("ExtractAllPending")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    public ActionResult<AmbilightExtractAllResponse> ExtractAllPending()
    {
        var entryPoint = AmbilightEntryPoint.Instance;
        if (entryPoint?.Extractor == null)
        {
            return StatusCode(500, new { error = "Ambilight service not running" });
        }

        int added = entryPoint.EnqueueAllPending();
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var message = added == 0
            ? "Every pending video is already in the extraction queue."
            : $"{added} videos added to the extraction queue.";
        if (added > 0 && !ExtractionWindow.IsOpen(config, DateTime.Now))
        {
            message += $" They will be extracted during the extraction window ({ExtractionWindow.Describe(config)}, server time).";
        }

        return Accepted(new AmbilightExtractAllResponse { QueuedCount = added, Message = message });
    }

    /// <summary>
    /// Extraction queue: videos being extracted, then waiting videos in order, with what the page needs
    /// to estimate when each one will be extracted (server time, extraction window, slots).
    /// </summary>
    [HttpGet("Queue")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<AmbilightQueueResponse> GetQueue()
    {
        var entryPoint = AmbilightEntryPoint.Instance;
        var extractor = entryPoint?.Extractor;
        if (extractor == null || entryPoint?.Storage == null)
        {
            return StatusCode(500, new { error = "Ambilight service not running" });
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var response = new AmbilightQueueResponse
        {
            ServerTime = DateTimeOffset.Now,
            WindowEnabled = config.ExtractionWindowEnabled,
            WindowStart = config.ExtractionWindowStart,
            WindowEnd = config.ExtractionWindowEnd,
            WindowOpen = ExtractionWindow.IsOpen(config, DateTime.Now),
            MaxConcurrent = config.MaxConcurrentExtractions > 0 ? config.MaxConcurrentExtractions : 1,
        };

        foreach (var (id, startedAt) in extractor.Running)
        {
            var item = entryPoint.Storage.GetItem(id);
            response.Running.Add(new AmbilightQueueItem
            {
                ItemId = id,
                Name = item?.Name ?? id,
                StartedAt = startedAt,
                FramesCurrent = item?.ExtractionFramesCurrent ?? 0,
                FramesTotal = item?.ExtractionFramesTotal ?? 0,
            });
        }

        foreach (var entry in extractor.Queue.Snapshot())
        {
            response.Queued.Add(new AmbilightQueueItem { ItemId = entry.ItemId, Name = entry.Name, IgnoreWindow = entry.IgnoreWindow, AddedAt = entry.AddedAt });
        }

        return Ok(response);
    }

    /// <summary>
    /// Adds the given videos that have no ambilight data yet to the end of the queue, in the configured
    /// priority order (the Extraction Manager sends the videos matching its filters).
    /// </summary>
    [HttpPost("Queue")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public ActionResult<AmbilightExtractAllResponse> AddToQueue([FromBody] List<string>? itemIds)
    {
        var entryPoint = AmbilightEntryPoint.Instance;
        if (entryPoint?.Extractor == null)
        {
            return StatusCode(500, new { error = "Ambilight service not running" });
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in itemIds ?? new List<string>())
        {
            if (Guid.TryParse(id, out var guid))
            {
                ids.Add(guid.ToString("N"));
            }
        }

        int added = ids.Count == 0 ? 0 : entryPoint.EnqueueAllPending(ids);
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var message = added == 0
            ? "These videos are already extracted or in the extraction queue."
            : $"{added} videos added to the extraction queue.";
        if (added > 0 && !ExtractionWindow.IsOpen(config, DateTime.Now))
        {
            message += $" They will be extracted during the extraction window ({ExtractionWindow.Describe(config)}, server time).";
        }

        return Accepted(new AmbilightExtractAllResponse { QueuedCount = added, Message = message });
    }

    /// <summary>Moves a queued video to a position (0 = next).</summary>
    [HttpPost("Queue/{itemId}/Move")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult MoveInQueue([FromRoute, Required] string itemId, [FromQuery, Required] int position)
    {
        var extractor = AmbilightEntryPoint.Instance?.Extractor;
        if (extractor == null || !Guid.TryParse(itemId, out var guid))
        {
            return NotFound();
        }

        return extractor.MoveInQueue(guid.ToString("N"), position) ? NoContent() : NotFound();
    }

    /// <summary>Removes a video from the queue (it goes back to pending).</summary>
    [HttpDelete("Queue/{itemId}")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult RemoveFromQueue([FromRoute, Required] string itemId)
    {
        var extractor = AmbilightEntryPoint.Instance?.Extractor;
        if (extractor == null || !Guid.TryParse(itemId, out var guid))
        {
            return NotFound();
        }

        return extractor.Dequeue(guid.ToString("N")) ? NoContent() : NotFound();
    }

    /// <summary>Empties the queue. Running extractions continue.</summary>
    [HttpDelete("Queue")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<AmbilightExtractAllResponse> ClearQueue()
    {
        var extractor = AmbilightEntryPoint.Instance?.Extractor;
        int removed = extractor?.ClearQueue() ?? 0;
        return Ok(new AmbilightExtractAllResponse { QueuedCount = removed, Message = $"{removed} videos removed from the extraction queue." });
    }

    /// <summary>
    /// Triggers ambilight extraction for a specific item.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <returns>Extraction result.</returns>
    [HttpPost("Extract/{itemId}")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<AmbilightExtractResponse> ExtractItem([FromRoute, Required] string itemId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParse(itemId, out var guid))
            {
                return BadRequest(new { error = "Invalid item ID", itemId });
            }

            var libraryManager = GetLibraryManager();
            if (libraryManager == null)
            {
                return StatusCode(500, new { error = "LibraryManager not available" });
            }

            var item = libraryManager.GetItemById(guid);
            if (item == null)
            {
                return BadRequest(new { error = "Item not found", itemId });
            }

            if (string.IsNullOrEmpty(item.Path))
            {
                return BadRequest(new { error = "Item has no file path", itemName = item.Name });
            }

            // Get the entry point service
            var entryPoint = AmbilightEntryPoint.Instance;
            if (entryPoint == null)
            {
                return StatusCode(500, new { error = "Ambilight service not running" });
            }

            // Trigger extraction asynchronously
            _ = Task.Run(async () => await entryPoint.TriggerExtractionAsync(guid));

            return Accepted(new AmbilightExtractResponse
            {
                ItemId = guid,
                ItemName = item.Name,
                Message = "Added at the top of the extraction queue"
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { 
                error = ex.Message,
                type = ex.GetType().Name,
                stackTrace = ex.StackTrace 
            });
        }
    }

    /// <summary>
    /// Cancels extraction for an actively extracting item.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <returns>Result.</returns>
    [HttpPost("Extract/{itemId}/Cancel")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<AmbilightExtractResponse> CancelExtraction([FromRoute, Required] string itemId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParse(itemId, out var guid))
            {
                return BadRequest(new { error = "Invalid item ID", itemId });
            }

            var entryPoint = AmbilightEntryPoint.Instance;
            if (entryPoint?.Storage == null)
            {
                return StatusCode(500, new { error = "Ambilight service not running" });
            }

            // Call cancel directly if we had the extractor from entryPoint, but it's private.
            // Let's add a property to AmbilightEntryPoint to access the extractor service instead,
            // or trigger an event. Wait, entryPoint has _extractor as private.
            // Actually, we can add CancelExtraction on AmbilightEntryPoint.
            var success = entryPoint.CancelExtraction(guid.ToString("N"));

            if (success)
            {
                return Ok(new AmbilightExtractResponse
                {
                    ItemId = guid,
                    Message = "Cancellation requested"
                });
            }
            return NotFound(new AmbilightExtractResponse
            {
                ItemId = guid,
                Message = "Item not currently extracting"
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { 
                error = ex.Message,
                type = ex.GetType().Name
            });
        }
    }

    /// <summary>
    /// Deletes the ambilight binary for a specific item so it can be re-extracted.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <summary>
    /// Gets the extraction method chosen for each kind of video, the measurements behind it and the
    /// state of the last detection run.
    /// </summary>
    [HttpGet("HardwareCheck")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<AmbilightHardwareCheckResponse> GetHardwareCheck()
    {
        var core = AmbilightEntryPoint.Instance?.ExtractorCore;
        if (core == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var method = config.AmbilightExtractionMethod ?? string.Empty;
        var views = core.GetHardwareChecks()
            .Where(e => e.ExtractionMethod == method)
            .Select(e =>
            {
                var (speed, used, measured) = ExtractionEstimator.ExpectedSpeed(e, config.HardwareAcceleration, config.AllowCpuFallback);
                var best = e.Decide("auto", true).FirstOrDefault();
                return new AmbilightHardwareCheckView
                {
                    Codec = e.Codec,
                    PixelFormat = e.PixelFormat,
                    Width = e.Width,
                    Height = e.Height,
                    Hdr = e.Hdr,
                    SampleName = e.SampleName,
                    CheckedAt = e.CheckedAt,
                    UsedMethod = used?.Label,
                    BestMethod = best?.Label,
                    ExpectedFramesPerSecond = Math.Round(speed),
                    ExpectedIsMeasured = measured,
                    Trials = e.Trials.Select(t => new AmbilightHardwareCheckTrialView
                    {
                        Method = t.Method,
                        Ok = t.Ok,
                        Usable = t.Usable,
                        FramesPerSecond = t.FramesPerSecond,
                        ColorDifference = t.ColorDifference,
                        FrameShift = t.FrameShift,
                        Error = t.Error,
                        IsUsed = used != null && t.Chain.Equals(used),
                        IsBest = best != null && t.Chain.Equals(best),
                    }).ToList(),
                };
            })
            .ToList();

        return Ok(new AmbilightHardwareCheckResponse
        {
            Setting = config.HardwareAcceleration ?? "auto",
            Status = core.CheckStatus,
            Entries = views,
        });
    }

    /// <summary>
    /// Forgets the chosen extraction methods and times them again on one video of each kind (codec,
    /// pixel format, resolution) present in the libraries, the most recently added one. Kinds come from
    /// Jellyfin's media info, so the whole library is covered without probing files. Runs in the background.
    /// </summary>
    [HttpPost("HardwareCheck")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult StartHardwareCheck()
    {
        var entryPoint = AmbilightEntryPoint.Instance;
        var core = entryPoint?.ExtractorCore;
        if (entryPoint?.Storage == null || core == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var mediaSources = GetMediaSourceManager();
        if (mediaSources == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var samplePerKind = new Dictionary<string, string>(StringComparer.Ordinal);
        var items = entryPoint.Storage.EnumerateItems()
            .Where(i => !string.IsNullOrEmpty(i.FilePath))
            .OrderByDescending(i => DateTime.TryParse(i.JellyfinDateCreated, out var d) ? d : DateTime.MinValue);
        foreach (var item in items)
        {
            if (!Guid.TryParse(item.Id, out var id))
            {
                continue;
            }

            var video = MediaInfoReader.GetMainVideoStream(mediaSources, id);
            if (video != null)
            {
                samplePerKind.TryAdd(video.Kind, item.FilePath);
            }
        }

        var paths = samplePerKind.Values.ToList();

        return core.TryStartHardwareCheck(paths, entryPoint.ShutdownToken)
            ? Accepted()
            : Conflict("A hardware check is already running.");
    }

    /// <summary>
    /// Estimated time to extract every pending item with the current settings, one item at a time.
    /// </summary>
    [HttpGet("ExtractionEstimate")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<AmbilightExtractionEstimateResponse> GetExtractionEstimate()
    {
        var entryPoint = AmbilightEntryPoint.Instance;
        var libraryManager = GetLibraryManager();
        if (entryPoint?.Extractor == null || entryPoint.ExtractorCore == null || libraryManager == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var config = Plugin.Instance?.Configuration;
        var mediaSources = GetMediaSourceManager();
        var checks = entryPoint.ExtractorCore.GetHardwareChecks();
        var response = new AmbilightExtractionEstimateResponse();
        foreach (var pending in entryPoint.Extractor.GetItemsNeedingExtraction())
        {
            response.PendingItems++;
            var item = Guid.TryParse(pending.Id, out var guid) ? libraryManager.GetItemById(guid) : null;
            var (seconds, _) = item == null ? (null, null) : EstimateExtraction(item, mediaSources, checks, config);
            if (seconds is double s)
            {
                response.EstimatedItems++;
                response.TotalSeconds += s;
            }
        }

        return Ok(response);
    }

    [HttpDelete("Binary/{itemId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult DeleteBinary([FromRoute, Required] string itemId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(itemId) || !Guid.TryParse(itemId, out var guid))
            {
                return BadRequest(new { error = "Invalid item ID", itemId });
            }

            var config = Plugin.Instance?.Configuration;
            var dataFolder = string.IsNullOrWhiteSpace(config?.AmbilightDataFolder) ? "/data/ambilight" : config!.AmbilightDataFolder.Trim();
            var binPath = Path.Combine(dataFolder, guid.ToString("N") + ".bin");

            if (System.IO.File.Exists(binPath))
            {
                System.IO.File.Delete(binPath);
            }

            // We intentionally do not touch metadata here; the extractor service will
            // treat missing binaries as "needs extraction" on the next run.
            return NoContent();
        }
        catch (Exception ex)
        {
            return StatusCode(500, new
            {
                error = ex.Message,
                type = ex.GetType().Name,
                stackTrace = ex.StackTrace
            });
        }
    }
}

public class AmbilightStatusResponse
{
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public bool HasBinary { get; set; }
    public string? BinaryPath { get; set; }
    public long BinarySize { get; set; }
    public string? ExtractionStatus { get; set; }
    public int ExtractionProgress { get; set; }
    public ulong ExtractionFramesCurrent { get; set; }
    public ulong ExtractionFramesTotal { get; set; }
    public string? BinaryFormat { get; set; }

    /// <summary>
    /// Human-readable name of the extraction logic that produced the binary (AMb3 only), e.g.
    /// "Sobel edge-weighted" or "Linear-light averaging". Null for non-AMb3 or missing files.
    /// </summary>
    public string? ExtractionLogic { get; set; }

    /// <summary>How the video was decoded/downscaled for the last extraction (null if unknown).</summary>
    public string? ExtractionBackend { get; set; }

    /// <summary>Estimated extraction time with the current settings, in seconds (null if not measured yet).</summary>
    public double? EstimatedExtractionSeconds { get; set; }

    /// <summary>Extraction method the estimate is based on.</summary>
    public string? EstimatedExtractionMethod { get; set; }
}

public class AmbilightExtractionEstimateResponse
{
    /// <summary>Items waiting for extraction.</summary>
    public int PendingItems { get; set; }

    /// <summary>Pending items whose kind of video has been measured.</summary>
    public int EstimatedItems { get; set; }

    /// <summary>Sum of the estimates of <see cref="EstimatedItems"/>, in seconds.</summary>
    public double TotalSeconds { get; set; }
}

public class AmbilightHardwareCheckResponse
{
    /// <summary>Current hardware acceleration setting.</summary>
    public string Setting { get; set; } = "auto";

    public AmbilightInProcessExtractor.HardwareCheckStatus Status { get; set; } = new();

    /// <summary>Measurements for the current extraction logic, one per kind of video, most recent first.</summary>
    public IReadOnlyList<AmbilightHardwareCheckView> Entries { get; set; } = Array.Empty<AmbilightHardwareCheckView>();
}

public class AmbilightHardwareCheckView
{
    public string Codec { get; set; } = string.Empty;

    public string PixelFormat { get; set; } = string.Empty;

    public int Width { get; set; }

    public int Height { get; set; }

    public bool Hdr { get; set; }

    public string? SampleName { get; set; }

    public DateTimeOffset CheckedAt { get; set; }

    /// <summary>Method used with the current setting.</summary>
    public string? UsedMethod { get; set; }

    /// <summary>Method "Auto" would use.</summary>
    public string? BestMethod { get; set; }

    /// <summary>Expected whole-extraction speed with the current setting (0 if unknown).</summary>
    public double ExpectedFramesPerSecond { get; set; }

    /// <summary>True when <see cref="ExpectedFramesPerSecond"/> comes from a real extraction.</summary>
    public bool ExpectedIsMeasured { get; set; }

    public List<AmbilightHardwareCheckTrialView> Trials { get; set; } = new();
}

public class AmbilightHardwareCheckTrialView
{
    public string Method { get; set; } = string.Empty;

    public bool Ok { get; set; }

    public bool Usable { get; set; }

    public double FramesPerSecond { get; set; }

    public double? ColorDifference { get; set; }

    public int FrameShift { get; set; }

    public string? Error { get; set; }

    public bool IsUsed { get; set; }

    public bool IsBest { get; set; }
}

public class AmbilightExtractResponse
{
    public Guid ItemId { get; set; }
    public string? ItemName { get; set; }
    public string? Message { get; set; }
}

public class AmbilightQueueResponse
{
    public DateTimeOffset ServerTime { get; set; }

    public bool WindowEnabled { get; set; }

    public string? WindowStart { get; set; }

    public string? WindowEnd { get; set; }

    public bool WindowOpen { get; set; }

    public int MaxConcurrent { get; set; }

    /// <summary>Videos being extracted.</summary>
    public List<AmbilightQueueItem> Running { get; set; } = new();

    /// <summary>Videos waiting, in the order they will start.</summary>
    public List<AmbilightQueueItem> Queued { get; set; } = new();
}

public class AmbilightQueueItem
{
    public string ItemId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Started by the user for this video: may start outside the extraction window.</summary>
    public bool IgnoreWindow { get; set; }

    public DateTimeOffset? AddedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public ulong FramesCurrent { get; set; }

    public ulong FramesTotal { get; set; }
}

public class AmbilightExtractAllResponse
{
    public int QueuedCount { get; set; }
    public string? Message { get; set; }
}

internal static class BinaryFormatDetector
{
    /// <summary>
    /// Detects binary format by reading the first 4 bytes (magic) of a .bin file.
    /// Returns "amb2", "amb3", or null if undetectable.
    /// </summary>
    public static string? DetectFormat(string binPath)
    {
        try
        {
            if (!System.IO.File.Exists(binPath))
                return null;

            using var fs = System.IO.File.OpenRead(binPath);
            var magic = new byte[4];
            int read = fs.Read(magic, 0, 4);
            if (read < 4)
                return null;

            if (Amb3Format.IsAm3Magic(magic))
                return "amb3";
            if (Amb3Format.IsAm2Magic(magic))
                return "amb2";

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the extraction-logic name from an AMb3 file header. Returns null for non-AMb3 or
    /// missing files. Files predating the field read back as the default edge-weighted logic.
    /// </summary>
    public static string? DetectExtractionLogic(string binPath)
    {
        var code = Amb3Format.ReadExtractionLogic(binPath);
        return code == null ? null : ExtractionLogicFactory.DisplayName(code.Value);
    }
}
