// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Globalization;

namespace Jellyfin.Plugin.Ambilight.Services;

/// <summary>
/// Daily time window in which queued extractions may start (server local time). An extraction that
/// is running when the window closes is finished; only the next ones wait for the window to open.
/// </summary>
public static class ExtractionWindow
{
    /// <summary>Parses "HH:mm" (or "H:mm"); false when the value is not a time of day.</summary>
    public static bool TryParse(string? value, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (TimeSpan.TryParseExact(value.Trim(), new[] { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1))
        {
            time = parsed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="timeOfDay"/> falls in [start, end). The window may cross midnight
    /// (22:00-06:00). start == end means the whole day.
    /// </summary>
    public static bool IsOpen(TimeSpan timeOfDay, TimeSpan start, TimeSpan end)
    {
        if (start == end)
        {
            return true;
        }

        return start < end
            ? timeOfDay >= start && timeOfDay < end
            : timeOfDay >= start || timeOfDay < end;
    }

    /// <summary>Whether queued extractions may start now. Open when the window is disabled or invalid.</summary>
    public static bool IsOpen(PluginConfiguration config, DateTime localNow)
    {
        if (!config.ExtractionWindowEnabled
            || !TryParse(config.ExtractionWindowStart, out var start)
            || !TryParse(config.ExtractionWindowEnd, out var end))
        {
            return true;
        }

        return IsOpen(localNow.TimeOfDay, start, end);
    }

    /// <summary>"00:00-06:00", for logs and messages.</summary>
    public static string Describe(PluginConfiguration config)
        => $"{config.ExtractionWindowStart}-{config.ExtractionWindowEnd}";
}
