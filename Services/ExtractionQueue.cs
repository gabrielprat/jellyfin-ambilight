// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Plugin.Ambilight.Services;

/// <summary>One video waiting in the extraction queue.</summary>
public sealed class ExtractionQueueEntry
{
    public string ItemId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Started by the user for this video: may start outside the extraction window.</summary>
    public bool IgnoreWindow { get; set; }

    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>
/// Ordered list of videos waiting for extraction. Thread-safe; every change is saved to a JSON file so
/// that the queue survives a restart. Running extractions are not in the queue.
/// </summary>
public sealed class ExtractionQueue
{
    private readonly object _lock = new();
    private readonly List<ExtractionQueueEntry> _entries = new();
    private readonly Func<string?> _filePath;

    /// <param name="filePath">Where to save the queue; null or empty disables saving.</param>
    public ExtractionQueue(Func<string?> filePath)
    {
        _filePath = filePath;
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Copy of the entries, in order.</summary>
    public List<ExtractionQueueEntry> Snapshot()
    {
        lock (_lock)
        {
            return _entries.Select(Clone).ToList();
        }
    }

    public bool Contains(string itemId)
    {
        lock (_lock)
        {
            return IndexOf(itemId) >= 0;
        }
    }

    /// <summary>
    /// Adds a video at the end, or at the front. A video already queued keeps its place, unless
    /// <paramref name="atFront"/> is set: then it moves to the front (and keeps
    /// <see cref="ExtractionQueueEntry.IgnoreWindow"/> if either asked for it).
    /// </summary>
    /// <returns>True when the video was added or moved.</returns>
    public bool Add(string itemId, string name, bool atFront = false, bool ignoreWindow = false)
    {
        lock (_lock)
        {
            int index = IndexOf(itemId);
            if (index >= 0)
            {
                if (!atFront)
                {
                    return false;
                }

                var existing = _entries[index];
                _entries.RemoveAt(index);
                existing.IgnoreWindow |= ignoreWindow;
                _entries.Insert(0, existing);
            }
            else
            {
                var entry = new ExtractionQueueEntry { ItemId = itemId, Name = name, IgnoreWindow = ignoreWindow, AddedAt = DateTimeOffset.UtcNow };
                if (atFront)
                {
                    _entries.Insert(0, entry);
                }
                else
                {
                    _entries.Add(entry);
                }
            }

            Save();
            return true;
        }
    }

    public bool Remove(string itemId)
    {
        lock (_lock)
        {
            int index = IndexOf(itemId);
            if (index < 0)
            {
                return false;
            }

            _entries.RemoveAt(index);
            Save();
            return true;
        }
    }

    /// <summary>Moves a queued video to <paramref name="position"/> (0 = next), clamped to the queue.</summary>
    public bool Move(string itemId, int position)
    {
        lock (_lock)
        {
            int index = IndexOf(itemId);
            if (index < 0)
            {
                return false;
            }

            var entry = _entries[index];
            _entries.RemoveAt(index);
            position = Math.Clamp(position, 0, _entries.Count);
            _entries.Insert(position, entry);
            Save();
            return true;
        }
    }

    /// <summary>Empties the queue and returns the ids that were in it.</summary>
    public List<string> Clear()
    {
        lock (_lock)
        {
            var ids = _entries.Select(e => e.ItemId).ToList();
            _entries.Clear();
            Save();
            return ids;
        }
    }

    /// <summary>
    /// Removes and returns the first video allowed to start: any video when the extraction window is
    /// open, otherwise only those started by the user (<see cref="ExtractionQueueEntry.IgnoreWindow"/>).
    /// </summary>
    public ExtractionQueueEntry? TakeNext(bool windowOpen)
    {
        lock (_lock)
        {
            int index = _entries.FindIndex(e => windowOpen || e.IgnoreWindow);
            if (index < 0)
            {
                return null;
            }

            var entry = _entries[index];
            _entries.RemoveAt(index);
            Save();
            return entry;
        }
    }

    /// <summary>Loads the saved queue, keeping the entries <paramref name="keep"/> accepts.</summary>
    public void Load(Func<ExtractionQueueEntry, bool> keep)
    {
        lock (_lock)
        {
            _entries.Clear();
            var path = _filePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }

            try
            {
                var saved = JsonSerializer.Deserialize<List<ExtractionQueueEntry>>(File.ReadAllText(path)) ?? new List<ExtractionQueueEntry>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in saved)
                {
                    if (!string.IsNullOrEmpty(entry.ItemId) && seen.Add(entry.ItemId) && keep(entry))
                    {
                        _entries.Add(entry);
                    }
                }
            }
            catch (Exception)
            {
                // A corrupt file only loses the queue, never the extractions.
                _entries.Clear();
            }

            Save();
        }
    }

    private int IndexOf(string itemId)
        => _entries.FindIndex(e => string.Equals(e.ItemId, itemId, StringComparison.OrdinalIgnoreCase));

    private static ExtractionQueueEntry Clone(ExtractionQueueEntry e)
        => new() { ItemId = e.ItemId, Name = e.Name, IgnoreWindow = e.IgnoreWindow, AddedAt = e.AddedAt };

    private void Save()
    {
        var path = _filePath();
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, path, true);
        }
        catch (Exception)
        {
            // Saving is best effort: the queue in memory stays correct.
        }
    }
}
