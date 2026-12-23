// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;

namespace XenoAtom.Melody.LogService.Tests;

/// <summary>Reads a store without a service, as text.</summary>
internal static class LogStoreText
{
    /// <summary>Opens a store and adds all copies of the kernel log, which the server does in its turns.</summary>
    internal static LogStore OpenWithImports(LogStoreOptions options)
    {
        var store = new LogStore(options);
        while (store.HasImports) store.ImportNext();
        return store;
    }

    internal static List<LogEntry> QueryAll(this LogStore store, LogQuery query)
    {
        LogSearch search = store.BeginSearch(query);
        while (store.Search(search))
        {
        }

        var entries = new List<LogEntry>();
        for (Queue<long> ids = search.TakeIds(); ids.Count > 0;) entries.AddRange(store.ReadEntries(search, ids));
        return entries;
    }

    internal static List<LogBoot> ReadAllBoots(this LogStore store)
    {
        var boots = new List<LogBoot>();
        (long, int)? last = null;
        while (store.ReadBoots(ref last) is { Count: > 0 } next) boots.AddRange(next);
        return boots;
    }

    /// <summary>Gets a line about the boot, and then one for each message.</summary>
    internal static string[] QueryLines(this LogStore store, int boot, int count, LogLevel level = LogLevel.Trace)
    {
        try
        {
            List<LogEntry> entries = store.QueryAll(new LogQuery(boot, level, Count: count));
            LogBoot found = store.ReadAllBoots().Single(other => other.Boot == boot);
            string end = boot == 0 ? "is running." : found.Ended is null ? "did not end normally." : "ended normally.";
            return [string.Create(CultureInfo.InvariantCulture, $"The boot of {found.Started:yyyy-MM-dd HH:mm:ss} UTC (kernel {found.Kernel}) {end}"), .. entries.Select(Format)];
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            return ["The log has no such boot."];
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.WrongState)
        {
            return ["The log cannot be read."];
        }
    }

    internal static string Format(LogEntry entry) => SystemLog.Format((long)entry.Uptime.TotalMilliseconds, entry.Level, entry.Component, entry.Logger,
        entry.EventId == 0 ? null : entry.EventId.ToString(CultureInfo.InvariantCulture), entry.Text, entry.Exception);
}
