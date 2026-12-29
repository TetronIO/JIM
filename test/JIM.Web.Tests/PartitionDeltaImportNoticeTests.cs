// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Collections.Generic;
using Bunit;
using JIM.Models.Staging;
using JIM.Web.Shared;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// Covers when the Scope tab warns that a partition's next Delta Import will read every object: only where JIM would
/// otherwise be expected to read just the changes, and nowhere else.
/// </summary>
[TestFixture]
public class PartitionDeltaImportNoticeTests : JimComponentTestContext
{
    private static readonly ImportWatermarkDescription Usn = new() { Kind = "Update Sequence Number", Points = [new ImportWatermarkPoint { Number = 48213 }] };

    private static ConnectedSystemPartition Partition(bool selected) =>
        new() { Id = 70, Name = "dc=corp,dc=local", ExternalId = "dc=corp,dc=local", Selected = selected };

    private static Dictionary<int, DescribedPartitionWatermark> Holding(ImportWatermarkDescription? description) => new()
    {
        [70] = new DescribedPartitionWatermark
        {
            PartitionId = 70,
            Value = "{\"Kind\":\"Usn\",\"Usn\":48213}",
            RecordedAt = DateTime.UtcNow.AddMinutes(-12),
            Description = description
        }
    };

    private static Dictionary<int, DescribedPartitionWatermark> HoldingNone() => new();

    private bool NoticeShown(ConnectedSystemPartition partition, IReadOnlyDictionary<int, DescribedPartitionWatermark>? watermarks, bool hasBeenImported = true)
    {
        var cut = Render<PartitionDeltaImportNotice>(p => p
            .Add(c => c.Partition, partition)
            .Add(c => c.Watermarks, watermarks)
            .Add(c => c.HasBeenImported, hasBeenImported));

        return cut.FindAll("[data-testid=jim-scope-partition-notice]").Count == 1;
    }

    [Test]
    public void PartitionDeltaImportNotice_NextDeltaImportReadsChanges_ShowsNothing()
    {
        Assert.That(NoticeShown(Partition(selected: true), Holding(Usn)), Is.False);
    }

    [Test]
    public void PartitionDeltaImportNotice_ImportedSystemPartitionWithNoWatermark_IsShown()
    {
        Assert.That(NoticeShown(Partition(selected: true), HoldingNone()), Is.True);
    }

    [Test]
    public void PartitionDeltaImportNotice_WatermarkItsConnectorCannotRead_IsShown()
    {
        // A value its Connector finds no watermark in is no baseline: the next Delta Import reads in full, as for none.
        Assert.That(NoticeShown(Partition(selected: true), Holding(description: null)), Is.True);
    }

    [Test]
    public void PartitionDeltaImportNotice_SystemNeverImported_ShowsNothing()
    {
        // A first import reads everything, as anyone would expect; a notice on every partition of a new Connected System
        // would say nothing.
        Assert.That(NoticeShown(Partition(selected: true), HoldingNone(), hasBeenImported: false), Is.False);
    }

    [Test]
    public void PartitionDeltaImportNotice_DeselectedPartition_ShowsNothing()
    {
        Assert.That(NoticeShown(Partition(selected: false), HoldingNone()), Is.False);
    }

    [Test]
    public void PartitionDeltaImportNotice_ConnectorWithoutPartitionWatermarks_ShowsNothing()
    {
        Assert.That(NoticeShown(Partition(selected: true), null), Is.False);
    }
}
