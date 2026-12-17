// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Application.Localisation;
using JIM.Application.Resources;
using JIM.Models.Localisation;
using JIM.Models.Transactional;
using JIM.Worker.Processors;

namespace JIM.Worker.Tests.Processors;

/// <summary>
/// What an import reports for an exported change it found not confirmed once more than one import in a row has (#3247):
/// the report every import has always made, then how many imports in a row have not confirmed the export and when the
/// first of them began, in every language the portal offers. The first import of a run reports the message alone.
/// </summary>
[TestFixture]
public class NotConfirmedRunMessageTests
{
    private static readonly DateTime FirstImport = new(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);

    private static JimMessage NotConfirmed() =>
        ActivityMessage.Create(nameof(ActivityMessages.ExportNotConfirmedByImport), ActivityMessage.Plain(2), "title, jobSummary");

    [Test]
    public void WithNotConfirmedRun_FirstImportOfTheRun_ReportsTheMessageAlone()
    {
        var pendingExport = new PendingExport();
        pendingExport.RecordNotConfirmedImport(FirstImport);

        var message = SyncImportTaskProcessor.WithNotConfirmedRun(NotConfirmed(), pendingExport);

        Assert.That(message.ToEnglish(), Is.EqualTo(NotConfirmed().ToEnglish()));
    }

    [Test]
    public void WithNotConfirmedRun_NoPendingExport_ReportsTheMessageAlone()
    {
        Assert.That(SyncImportTaskProcessor.WithNotConfirmedRun(NotConfirmed(), null).ToEnglish(), Is.EqualTo(NotConfirmed().ToEnglish()));
    }

    [Test]
    public void WithNotConfirmedRun_ThirdImportInARow_SaysHowManyAndSinceWhen_AndTranslates()
    {
        var pendingExport = new PendingExport();
        pendingExport.RecordNotConfirmedImport(FirstImport);
        pendingExport.RecordNotConfirmedImport(FirstImport.AddHours(1));
        pendingExport.RecordNotConfirmedImport(FirstImport.AddHours(2));

        var message = SyncImportTaskProcessor.WithNotConfirmedRun(NotConfirmed(), pendingExport);
        var firstImportShown = FirstImport.ToLocalTime().ToString("dd MMM yyyy HH:mm:ss", CultureInfo.GetCultureInfo("en-GB"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.ToEnglish(), Is.EqualTo(NotConfirmed().ToEnglish() +
                $" 3 imports in a row have now not confirmed this export, the first of them at {firstImportShown}."));
            Assert.That(MessageRenderer.Render(message, CultureInfo.GetCultureInfo("fr"), CultureInfo.GetCultureInfo("fr")),
                Does.Contain("3 importations consécutives n’ont pas confirmé cette exportation"));
            Assert.That(MessageRenderer.Render(message, CultureInfo.GetCultureInfo("de"), CultureInfo.GetCultureInfo("de")),
                Does.Contain("3 Importe in Folge haben diesen Export nicht bestätigt"));
        }
    }
}
