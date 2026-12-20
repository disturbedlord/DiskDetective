using System.Collections.Concurrent;
using DiskDetective.Core.Interfaces;
using DiskDetective.Core.Models;

namespace DiskDetective.Tests.TestSupport;

public sealed class InMemoryScanSink : IScanSink
{
    public ConcurrentBag<ScanEntryRecord> Entries { get; } = new();
    public ConcurrentBag<ScanIssue> Issues { get; } = new();

    public void WriteEntry(in ScanEntryRecord record) => Entries.Add(record);

    public void WriteIssue(ScanIssue issue) => Issues.Add(issue);
}
