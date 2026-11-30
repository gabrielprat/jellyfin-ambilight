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
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Ambilight.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Ambilight.Tasks;

/// <summary>
/// Scheduled task to extract ambilight data for all pending videos.
/// This task can be triggered manually from the Jellyfin dashboard or via API.
/// </summary>
public class ExtractPendingAmbilightTask : IScheduledTask
{
    private readonly ILogger<ExtractPendingAmbilightTask> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly PluginConfiguration _config;


    public ExtractPendingAmbilightTask(
        ILogger<ExtractPendingAmbilightTask> logger,
        ILoggerFactory loggerFactory,
        ILibraryManager libraryManager)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _libraryManager = libraryManager;
        _config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
    }

    private PluginConfiguration Config => Plugin.Instance?.Configuration ?? _config;

    public string Name => "Extract Pending Ambilight Data";

    public string Key => "ExtractPendingAmbilight";

    public string Description => "Extracts ambilight data for all videos that don't have it yet. Videos are processed sequentially.";

    public string Category => "Ambilight";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Pending videos go to the plugin's extraction queue, which extracts them in order (and
        // within the extraction window, if one is set). The task follows them until they are done,
        // so that the dashboard shows the progress; cancelling the task removes them from the queue.
        var entryPoint = Server.AmbilightEntryPoint.Instance;
        var extractor = entryPoint?.Extractor;
        if (entryPoint == null || extractor == null)
        {
            _logger.LogWarning("[Ambilight] Extraction service not running; nothing queued");
            progress.Report(100);
            return;
        }

        var ids = extractor.GetItemsNeedingExtraction().Select(i => i.Id).ToList();
        int added = entryPoint.EnqueueAllPending();
        _logger.LogInformation("[Ambilight] Scheduled extraction: {Count} videos pending, {Added} added to the queue", ids.Count, added);
        if (ids.Count == 0)
        {
            progress.Report(100);
            return;
        }

        try
        {
            while (true)
            {
                int remaining = ids.Count(id => extractor.Queue.Contains(id) || extractor.Running.ContainsKey(id));
                progress.Report((double)(ids.Count - remaining) / ids.Count * 100.0);
                if (remaining == 0)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var id in ids)
            {
                extractor.Dequeue(id);
            }

            _logger.LogInformation("[Ambilight] Scheduled extraction cancelled: its videos were removed from the queue");
            throw;
        }

        _logger.LogInformation("[Ambilight] Scheduled extraction completed: {Count} videos processed", ids.Count);
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        // Don't run automatically - only when triggered manually or via API
        return Array.Empty<TaskTriggerInfo>();
    }
}
