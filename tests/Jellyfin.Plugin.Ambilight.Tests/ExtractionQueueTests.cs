// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Jellyfin Ambilight Contributors
// This file is part of Jellyfin Ambilight Plugin.
// Jellyfin Ambilight Plugin is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Ambilight.Services;
using Xunit;

namespace Jellyfin.Plugin.Ambilight.Tests;

public class ExtractionQueueTests
{
    private static string[] Ids(ExtractionQueue q) => q.Snapshot().Select(e => e.ItemId).ToArray();

    [Fact]
    public void Add_KeepsOrderAndIgnoresDuplicates()
    {
        var q = new ExtractionQueue(() => null);
        Assert.True(q.Add("a", "A"));
        Assert.True(q.Add("b", "B"));
        Assert.False(q.Add("a", "A"));
        Assert.Equal(new[] { "a", "b" }, Ids(q));
    }

    [Fact]
    public void AddAtFront_MovesAnExistingVideoAndKeepsIgnoreWindow()
    {
        var q = new ExtractionQueue(() => null);
        q.Add("a", "A");
        q.Add("b", "B");
        q.Add("c", "C");
        Assert.True(q.Add("c", "C", atFront: true, ignoreWindow: true));
        Assert.Equal(new[] { "c", "a", "b" }, Ids(q));
        Assert.True(q.Snapshot()[0].IgnoreWindow);
    }

    [Fact]
    public void Move_ClampsThePosition()
    {
        var q = new ExtractionQueue(() => null);
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            q.Add(id, id);
        }

        Assert.True(q.Move("d", 1));
        Assert.Equal(new[] { "a", "d", "b", "c" }, Ids(q));
        Assert.True(q.Move("a", 99));
        Assert.Equal(new[] { "d", "b", "c", "a" }, Ids(q));
        Assert.True(q.Move("c", -5));
        Assert.Equal(new[] { "c", "d", "b", "a" }, Ids(q));
        Assert.False(q.Move("zzz", 0));
    }

    [Fact]
    public void TakeNext_OutsideTheWindowOnlyTakesVideosStartedByTheUser()
    {
        var q = new ExtractionQueue(() => null);
        q.Add("a", "A");
        q.Add("b", "B");
        Assert.Null(q.TakeNext(windowOpen: false));

        q.Add("manual", "M", atFront: false, ignoreWindow: true);
        Assert.Equal("manual", q.TakeNext(windowOpen: false)!.ItemId);
        Assert.Equal("a", q.TakeNext(windowOpen: true)!.ItemId);
        Assert.Equal(new[] { "b" }, Ids(q));
    }

    [Fact]
    public void Queue_SurvivesARestart()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ambilight-queue-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "extraction-queue.json");
        try
        {
            var q = new ExtractionQueue(() => path);
            q.Add("a", "A");
            q.Add("b", "B", atFront: false, ignoreWindow: true);
            q.Add("c", "C");
            q.Move("c", 0);

            var reloaded = new ExtractionQueue(() => path);
            reloaded.Load(e => e.ItemId != "a");
            Assert.Equal(new[] { "c", "b" }, Ids(reloaded));
            Assert.True(reloaded.Snapshot()[1].IgnoreWindow);

            // The filtered entry is also gone from the file.
            var again = new ExtractionQueue(() => path);
            again.Load(_ => true);
            Assert.Equal(new[] { "c", "b" }, Ids(again));

            // A corrupt file gives an empty queue, not an exception.
            File.WriteAllText(path, "{not json");
            var corrupt = new ExtractionQueue(() => path);
            corrupt.Load(_ => true);
            Assert.Equal(0, corrupt.Count);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public void Clear_ReturnsTheRemovedIds()
    {
        var q = new ExtractionQueue(() => null);
        q.Add("a", "A");
        q.Add("b", "B");
        Assert.Equal(new[] { "a", "b" }, q.Clear());
        Assert.Equal(0, q.Count);
    }
}

public class ExtractionWindowTests
{
    private static TimeSpan T(string s)
    {
        Assert.True(ExtractionWindow.TryParse(s, out var t), s);
        return t;
    }

    [Theory]
    [InlineData("00:00", "06:00", "00:00", true)]
    [InlineData("00:00", "06:00", "05:59", true)]
    [InlineData("00:00", "06:00", "06:00", false)]
    [InlineData("00:00", "06:00", "23:59", false)]
    [InlineData("22:00", "06:00", "23:00", true)]
    [InlineData("22:00", "06:00", "03:00", true)]
    [InlineData("22:00", "06:00", "12:00", false)]
    [InlineData("22:00", "06:00", "21:59", false)]
    [InlineData("08:00", "08:00", "15:00", true)]
    public void IsOpen(string start, string end, string now, bool open)
        => Assert.Equal(open, ExtractionWindow.IsOpen(T(now), T(start), T(end)));

    [Fact]
    public void IsOpen_FromTheConfiguration()
    {
        var c = new PluginConfiguration { ExtractionWindowEnabled = true };
        Assert.False(ExtractionWindow.IsOpen(c, new DateTime(2026, 11, 30, 14, 0, 0)));
        Assert.True(ExtractionWindow.IsOpen(c, new DateTime(2026, 11, 30, 1, 0, 0)));

        c.ExtractionWindowEnabled = false;
        Assert.True(ExtractionWindow.IsOpen(c, new DateTime(2026, 11, 30, 14, 0, 0)));

        // An invalid time disables the window rather than blocking every extraction.
        c.ExtractionWindowEnabled = true;
        c.ExtractionWindowStart = "bad";
        Assert.True(ExtractionWindow.IsOpen(c, new DateTime(2026, 11, 30, 14, 0, 0)));

        Assert.False(ExtractionWindow.TryParse("24:00", out _));
        Assert.True(ExtractionWindow.TryParse("7:30", out var t) && t == new TimeSpan(7, 30, 0));
    }
}
