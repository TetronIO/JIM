// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using Bunit;
using JIM.Models.Core;
using JIM.Web.Shared;
using NUnit.Framework;

namespace JIM.Web.Tests;

/// <summary>
/// A Metaverse Object list's cell shows the value whatever the attribute's data type; it once read only text, so a date
/// or Boolean column was a column of empty values.
/// </summary>
[TestFixture]
public class MetaverseListValueTests : JimComponentTestContext
{
    [Test]
    public void Text_ShowsTheText() =>
        Assert.That(RenderText(AttributeDataType.Text, v => v.StringValue = "Finance"), Is.EqualTo("Finance"));

    [Test]
    public void DateTime_ShowsTheAttributeDate()
    {
        var date = new DateTime(2026, 7, 12, 0, 0, 0, DateTimeKind.Utc);

        Assert.That(RenderText(AttributeDataType.DateTime, v => v.DateTimeValue = date), Is.EqualTo(date.ToFriendlyAttributeDate()));
    }

    [Test]
    public void Number_ShowsTheNumber_ZeroIncluded() =>
        Assert.That(RenderText(AttributeDataType.Number, v => v.IntValue = 0), Is.EqualTo("0"));

    [Test]
    public void LongNumber_ShowsTheNumber() =>
        Assert.That(RenderText(AttributeDataType.LongNumber, v => v.LongValue = 5000000000), Is.EqualTo("5000000000"));

    [Test]
    public void Decimal_ShowsTheNumber() =>
        Assert.That(RenderText(AttributeDataType.Decimal, v => v.DecimalValue = 1.5m), Is.EqualTo("1.5"));

    [Test]
    public void Guid_ShowsTheGuid()
    {
        var id = Guid.Parse("0b0f6d0a-57a4-4f0e-9f0b-0a4f6d1f7c11");

        Assert.That(RenderText(AttributeDataType.Guid, v => v.GuidValue = id), Is.EqualTo(id.ToString()));
    }

    [Test]
    public void Boolean_ShowsItsValue_FalseIncluded([Values] bool stored)
    {
        var cut = RenderValue(AttributeDataType.Boolean, v => v.BoolValue = stored);

        Assert.That(cut.FindComponent<BooleanValue>().Instance.Value, Is.EqualTo(stored));
    }

    [Test]
    public void NoValue_ShowsTheEmptyValue()
    {
        var cut = Render<MetaverseListValue>(p => p.Add(c => c.Value, null));

        Assert.That(cut.HasComponent<EmptyValue>(), Is.True);
    }

    [Test]
    public void AssertedNull_ShowsTheEmptyValue([Values(AttributeDataType.Text, AttributeDataType.DateTime, AttributeDataType.Boolean, AttributeDataType.Number)] AttributeDataType type)
    {
        var cut = RenderValue(type, v => v.NullValue = true);

        Assert.That(cut.HasComponent<EmptyValue>(), Is.True);
    }

    private string RenderText(AttributeDataType type, Action<MetaverseObjectAttributeValue> set) =>
        string.Concat(RenderValue(type, set).Nodes.Select(n => n.TextContent)).Trim();

    private IRenderedComponent<MetaverseListValue> RenderValue(AttributeDataType type, Action<MetaverseObjectAttributeValue> set)
    {
        var value = new MetaverseObjectAttributeValue { Attribute = new MetaverseAttribute { Name = "Any", Type = type } };
        set(value);
        return Render<MetaverseListValue>(p => p.Add(c => c.Value, value));
    }
}
