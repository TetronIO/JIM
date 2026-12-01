// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors;
using JIM.Connectors.Resources;
using JIM.Models.Localisation;
using JIM.Scim;
using JIM.Scim.Resources;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The SCIM Connectors' words to an administrator moved into their catalogues (#3103). Each message's English must be
/// exactly the text the Connector wrote before, built here from the same values, so the REST API, logs and integration
/// scenarios read as they did; and it must read in French.
/// </summary>
[TestFixture]
public class ScimConnectorMessageTests
{
    private const string Name = "employeeType";
    private const string Path = "/Users";
    private const string Status = "400";
    private const string ScimType = "invalidValue";
    private const string Detail = "The value is not allowed.";
    private const string Said = "Unauthorised.";

    [OneTimeSetUp]
    public void RegisterCatalogues() => BuiltInConnectorCatalogues.EnsureRegistered();

    private static JimMessage Client(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.ScimClient, key, arguments);

    private static JimMessage Provider(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(BuiltInConnectorCatalogues.ScimServiceProvider, key, arguments);

    private static JimMessage Shared(string key, params MessageArgument[] arguments) =>
        JimMessage.Create(ScimMessageCatalogues.Scim, key, arguments);

    private static IEnumerable<TestCaseData> EnglishAsBefore()
    {
        const int count = 2;
        const int page = 1234;
        var quoted = $"'{Name}', 'title'";

        yield return Case(Shared(nameof(ScimMessages.ResourceNotAnObject)), "The service provider returned a resource that is not a JSON object.");
        yield return Case(Shared(nameof(ScimMessages.SlotOverflowPrimary), count, "emails", "email"),
            $"The service provider returned {count} 'emails' entries marked primary, " + "but 'email' holds one value. The first was imported and the rest were not.");
        yield return Case(Shared(nameof(ScimMessages.SlotOverflowOfType), count, "emails", "work", "workEmail"),
            $"The service provider returned {count} 'emails' entries of type 'work', " + "but 'workEmail' holds one value. The first was imported and the rest were not.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Import_FetchingResources), "User", page), $"Fetching User resources (page {page:N0})...");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Import_AskingWhatItSupports)), "Asking the service provider what it supports...");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Import_SlotOverflows), count, "First."),
            $"{count} attribute values could not be imported because the service provider returned more entries than the corresponding flattened attribute holds. First occurrence: First.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Joined), "One.", "Two."), "One. Two.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Plan_KeycloakFullScan)),
            "Delta Import was requested, but the service provider is Keycloak, which does not update a resource's last-modified date for most changes " +
            "(group membership and renames made through SCIM, and anything changed in the Admin Console, the Admin REST API, LDAP federation or by the user). " +
            "Filtering on it would miss those changes, so every resource was read instead, and an object JIM holds that Keycloak no longer has is marked as deleted, " +
            "within this Run Profile's deletion limits. Set Change Detection to 'Full Scan' on the Connected System to stop this warning.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Plan_NoFilterAdvertised)),
            "Delta Import was requested, but the service provider does not advertise filtering, so JIM cannot ask it for only what changed. " +
            "Every resource was read instead, and an object JIM holds that the provider no longer has is marked as deleted, within this Run Profile's deletion limits. " +
            "If the provider does support filtering, set Change Detection to 'Last Modified Filter' on the Connected System.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Plan_NoWatermark)),
            "Delta Import was requested, but no watermark from a previous import was available, so JIM had nothing to ask for changes since. " +
            "Every resource was read instead, and an object JIM holds that the provider no longer has is marked as deleted, within this Run Profile's deletion limits. " +
            "Once a run like this has finished that check, it records a watermark and later Delta Imports read only what changed.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Plan_FilterRejected)),
            "Delta Import was requested and the service provider advertises filtering, but it rejected the filter JIM sent. " +
            "Every resource was read instead, and an object JIM holds that the provider no longer has is marked as deleted, within this Run Profile's deletion limits. " +
            "Set Change Detection to 'Full Scan' on the Connected System to stop JIM attempting the filter each run.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_NoOutcome)), "JIM did not receive an outcome for this change from the service provider.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_Abandoned), 30),
            $"The export run was cancelled, and the request for this change was still under way {30d:0} seconds later, " +
            "so JIM stopped waiting for it. Whether the service provider applied it is not known; the next import will show what it holds.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_FailedBeforeAnswer), "The connection was reset."),
            "The request for this change failed before the service provider answered it: The connection was reset. Whether the service provider applied it is not known; the next import will show what it holds.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_CreateReturnedNoId)),
            "The service provider accepted the create but returned no id, so JIM has nothing to identify the new resource by.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_NoObjectType)),
            "The Pending Export does not say which Connected System Object Type it applies to, so JIM cannot tell the service provider where to send it.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_NoSuchResourceType), "Device"),
            "The service provider does not publish a resource type named 'Device', so there is nowhere to send this change. Re-import the schema to pick up what it does publish.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_ResourceNotReturned)),
            "The service provider did not return the resource to update, so JIM cannot apply the change without risking clearing attributes it does not manage.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_NoWritableAttribute), quoted),
            $"The service provider's schema has no writable attribute named {quoted}. " +
            "The change was not sent, because exporting the rest would record it as applied when it was not. Re-import the schema and check the Attribute Flows targeting it.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_WriteOnlyAttributes), quoted),
            $"{quoted} is write-only on the service provider, so JIM never exports it through an Attribute Flow. " +
            "Nothing was sent. Remove the Attribute Flow targeting it. JIM delivers passwords only through Password Synchronisation, " +
            "which the SCIM Connector does not support yet.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_NoExternalId)),
            "The Connected System Object has no External ID, so JIM does not know which resource on the service provider to change. A Full Import will re-establish it.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_Unauthorized), Client(nameof(ScimClientConnectorMessages.Verbatim), Said)),
            "The service provider did not accept JIM's credentials (401). Check the Connected System's authentication " +
            $"settings, and that the token or client secret has not expired or been revoked. The provider said: {Said}");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Export_Forbidden), Said),
            "The service provider refused the change because the credentials JIM uses do not have permission to make it " +
            "(403). If it refuses every change, grant them the permissions or scopes the changes need at the service provider. " +
            "If it refuses only some objects, it is protecting them (Keycloak protects any account or group holding an administrative role), " +
            "so scope those objects out of the Synchronisation Rule. " +
            $"The provider said: {Said}");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_CreateReturnedNoId)),
            "The service provider accepted the create inside a bulk request but reported no location or id for it, so JIM has nothing to identify the new resource by.");

        var rejected = $"The service provider rejected the POST of {Path} inside a bulk request, reporting HTTP {Status}.";
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_Rejected), "POST", Path, Status), rejected);
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_RejectedWithType), "POST", Path, Status, ScimType), rejected + $" SCIM error type: {ScimType}.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_RejectedWithDetail), "POST", Path, Status, Detail), rejected + $" Provider detail: {Detail}");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_RejectedWithTypeAndDetail), "POST", Path, Status, ScimType, Detail),
            rejected + $" SCIM error type: {ScimType}." + $" Provider detail: {Detail}");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_UnknownOutcome), "The connection was reset."),
            "The bulk request carrying this change failed after it was sent, so JIM cannot tell whether the service provider applied it. " +
            "It is reported as failed and left in place rather than sent again, because resending a change that did apply would duplicate it. " +
            "The next import will show what actually landed. The bulk request failed with: The connection was reset.");
        yield return Case(Client(nameof(ScimClientConnectorMessages.Bulk_NoOutcome)),
            "The service provider did not report an outcome for this change in its bulk response, so JIM cannot confirm it was applied. " +
            "It is reported as failed rather than assumed successful; the next import will show whether it reached the service provider.");
        yield return Case(Provider(nameof(ScimServiceProviderConnectorMessages.Import_NoPreviousImport)),
            "A Delta Import was requested, but no previous import has recorded how far it read. Every resource was read instead, as a Full Import does, " +
            "and an object JIM holds that the store no longer has is marked as deleted, within this Run Profile's deletion limits. Once a run like this " +
            "has finished that check, it records how far it read and the next Delta Import reads only the changes after it.");
        yield return Case(Provider(nameof(ScimServiceProviderConnectorMessages.Import_SlotOverflows), count, "First."),
            $"{count} attribute values could not be imported because a resource held more entries than the corresponding flattened attribute holds. First occurrence: First.");
        yield return Case(Provider(nameof(ScimServiceProviderConnectorMessages.Joined), "One.", "Two."), "One. Two.");
    }

    private static TestCaseData Case(JimMessage message, string english) => new TestCaseData(message, english).SetArgDisplayNames(message.Key);

    [TestCaseSource(nameof(EnglishAsBefore))]
    public void Message_English_IsWhatTheConnectorWroteBefore(JimMessage message, string english)
    {
        Assert.That(message.ToEnglish(), Is.EqualTo(english));
    }

    [Test]
    public void Messages_InFrench_ReadInFrench()
    {
        var french = CultureInfo.GetCultureInfo("fr");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MessageRenderer.Render(Client(nameof(ScimClientConnectorMessages.Export_NoSuchResourceType), "Device"), french, french),
                Is.EqualTo("Le fournisseur de services ne publie aucun type de ressource nommé « Device » : ce changement n’a donc aucune destination. Réimportez le schéma pour récupérer ce qu’il publie."));
            Assert.That(MessageRenderer.Render(Shared(nameof(ScimMessages.ResourceNotAnObject)), french, french),
                Is.EqualTo("Le fournisseur de services a renvoyé une ressource qui n’est pas un objet JSON."));
            Assert.That(MessageRenderer.Render(Provider(nameof(ScimServiceProviderConnectorMessages.Import_SlotOverflows), 3, "Première."), french, french),
                Does.StartWith("3 valeurs d’attribut n’ont pas pu être importées"));
        }
    }
}
