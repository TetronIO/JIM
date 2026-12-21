// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors;
using JIM.Connectors.LDAP;
using JIM.Connectors.Resources;
using JIM.Models.Localisation;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The LDAP Connector's words to an administrator moved into its catalogue (#3103). Each message's English must be
/// exactly the text the Connector wrote before, built here from the same values, so the REST API, logs and integration
/// scenarios (Scenario 009 matches the watermark fallback warning) read as they did; and it must read in French and German.
/// </summary>
[TestFixture]
public class LdapConnectorMessageTests
{
    private const string Dn = "CN=Jane Doe,OU=Users,DC=jim,DC=test";
    private const string Container = "OU=Users";
    private const string DeletedObjects = "CN=Deleted Objects,DC=jim,DC=test";
    private const string Changelog = "cn=changelog";
    private const string Said = "00002098: SecErr: DSID-03150F94, problem 4003 (INSUFF_ACCESS_RIGHTS)";
    private const string Detail = "the directory did not return the container's entry";
    private const string LogDeleted = LdapConnectorConstants.RETRO_CHANGELOG_LOG_DELETED_ATTRIBUTE;
    private const string Plugin = "the Retro Changelog plug-in (" + LdapConnectorConstants.RETRO_CHANGELOG_PLUGIN_DN + ")";

    [OneTimeSetUp]
    public void RegisterCatalogues() => BuiltInConnectorCatalogues.EnsureRegistered();

    private static JimMessage Ldap(string key, params MessageArgument[] arguments) => LdapText.Of(key, arguments);

    private static IEnumerable<TestCaseData> EnglishAsBefore()
    {
        const long usn = 123456;
        const int partitions = 3;
        const string flags = "512";

        yield return Case(LdapText.Verbatim("Said."), "Said.");
        yield return Case(LdapText.Joined(LdapText.Verbatim("One."), LdapText.Verbatim("Two.")), "One. Two.");

        // Narration.
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingRootDse)), "Querying root DSE...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_FetchingObjects), "user", Container), $"Fetching user objects from {Container}...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_FetchingChangedObjects), "user", Container), $"Fetching changed user objects from {Container}...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingChangesSinceUsn), usn), $"Querying changes since USN {usn:N0}...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingChangesPerPartitionUsn), partitions), $"Querying changes in {partitions:N0} partitions, each since its own USN...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingDeletedObjects), "DC=jim,DC=test"), "Querying deleted objects in DC=jim,DC=test...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingChangelog), usn), $"Querying changelog since change number {usn:N0}...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingChangesSince), "20261201120000Z"), "Querying changes since 20261201120000Z...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_QueryingChangesPerPartitionWatermark), partitions),
            $"Querying changes in {partitions:N0} partitions, each since its own watermark...");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Discovery_SamplingObjects), "user", Container), $"Sampling user objects in {Container}...");

        // The partition phrase, and the import warnings and errors.
        yield return Case(Ldap(nameof(LdapConnectorMessages.Partitions_Empty)), "no partition");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Partitions_Single), "DC=a"), "the partition DC=a");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Partitions_List), "DC=a, DC=b", "DC=c"), "the partitions DC=a, DC=b and DC=c");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_NoWatermarkFallback), Ldap(nameof(LdapConnectorMessages.Partitions_Single), "DC=a")),
            "A Delta Import was requested, but JIM holds no Delta Import watermark for the partition DC=a to read changes from. " +
            "Every object in this Run Profile's partitions was read instead, as a Full Import does, and an object JIM holds that the directory no longer has " +
            "is marked as deleted, within this Run Profile's deletion limits. Once a run like this has finished that check, " +
            "it records a watermark for each partition it read, and the next Delta Import reads only the changes after it.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_NoPartitionSelected)),
            "This Delta Import read nothing: its Run Profile targets no selected partition, so there is nowhere to read changes from. " +
            "Select the partitions JIM manages on the Connected System's Scope tab.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_PinRejected), "dc1.jim.test", "host.jim.test"),
            "The directory advertises its domain controller as 'dc1.jim.test', but JIM could not open a connection to " +
            "that name, so it has not been pinned; this run and subsequent runs continue via 'host.jim.test'. This " +
            "usually means DNS on the JIM host does not resolve the domain controller's own name (split-horizon DNS, or a " +
            "directory reached through an alias or address). Resolve the name from the JIM host, or set the Preferred " +
            "Domain Controller setting on this Connected System to a name that resolves, to pin a domain controller and " +
            "get consistent delta imports.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_ObjectTypeNotMatched), "top,person"),
            "ConvertLdapResults: Couldn't match object type to object classes received: top,person");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Import_AttributeNotInSchema), "mail"), "Search result attribute 'mail' not found in schema!");

        // The Deleted Objects container.
        yield return Case(Ldap(nameof(LdapConnectorMessages.DeletedObjects_DeniedForDeltaImport), DeletedObjects),
            $"Deletions cannot be detected: the account JIM connects as is not allowed to list the Deleted Objects container ({DeletedObjects}), " +
            "so objects deleted in the directory would stay in JIM. Grant the account List Contents, Read Property and Read Permissions on that container " +
            "(see the LDAP Connector documentation, Service Account Permissions), or run a Full Import, which detects deletions by absence.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.DeletedObjects_Undetermined), DeletedObjects, Detail),
            $"JIM could not confirm that the account it connects as can list the Deleted Objects container ({DeletedObjects}): {Detail}. " +
            "If it cannot, Delta Imports from this domain import no deletions. " +
            "Granting Read Permissions on that container alongside List Contents and Read Property lets JIM give a definite answer.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.DeletedObjects_SearchRefused), DeletedObjects, Said),
            $"Deletions were not detected in {DeletedObjects}: the directory refused the search ({Said}). " +
            "Objects deleted since the last import may still be present in JIM.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.DeletedObjects_LimitExceeded), DeletedObjects),
            $"Deletions were not detected in {DeletedObjects}: the directory returned more deleted objects than it answers in one search, and none of them were imported. " +
            "Objects deleted since the last import are still present in JIM; a Full Import detects them by absence.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.DeletedObjects_ContainerMissing), DeletedObjects),
            $"Deletions were not detected in {DeletedObjects}: the container was not found. " +
            "Objects deleted since the last import may still be present in JIM.");

        // The changelog.
        const string changelogRemedy =
            "Run a Full Import, which also detects deletions by absence, or enable the directory's changelog (389 Directory Server: the Retro Changelog plug-in) " +
            "and grant the account read access to it; the LDAP Connector documentation, under Service Account Permissions, gives the detail.";
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_NotFoundForDeltaImport), Changelog),
            $"Changes cannot be detected: the directory provides no changelog at {Changelog}, or none the account JIM connects as may read, " +
            "so additions, updates and deletions since the last import would go unnoticed. " + changelogRemedy);
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_RefusedForDeltaImport), Changelog, "insufficient access rights"),
            $"Changes cannot be detected: the directory refused to read the changelog at {Changelog} (insufficient access rights), " +
            "so additions, updates and deletions since the last import would go unnoticed. " + changelogRemedy);
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_Undetermined), Changelog, Detail),
            $"JIM could not confirm that the account it connects as can read the changelog at {Changelog}: {Detail}. " +
            "If it cannot, Delta Imports from this directory detect no changes.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_LogDeletedNotSet), LogDeleted), $"{LogDeleted} is not set");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_LogDeletedIs), LogDeleted, "off"), $"{LogDeleted} is off");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_DeletedEntriesNotRecordedForDeltaImport), LdapConnectorConstants.RETRO_CHANGELOG_PLUGIN_DN,
                Ldap(nameof(LdapConnectorMessages.Changelog_LogDeletedIs), LogDeleted, "off"), LogDeleted),
            $"Deletions cannot be detected: {Plugin} is not recording deleted entries ({LogDeleted} is off), " +
            "so objects deleted in the directory would stay in JIM. " +
            $"Set {LogDeleted} to on on that entry and restart the directory, or run a Full Import, which detects deletions by absence; " +
            "the LDAP Connector documentation, under Service Account Permissions, gives the detail.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_DeletedEntryRecordingUndetermined), LdapConnectorConstants.RETRO_CHANGELOG_PLUGIN_DN, Detail),
            $"JIM could not confirm that {Plugin} records deleted entries: {Detail}. " +
            "Grant the account it connects as read access to that entry (the LDAP Connector documentation, under Service Account Permissions, asks for read on cn=config for 389 Directory Server); " +
            "if the plug-in is not recording deleted entries, Delta Imports would miss deletions.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Changelog_UnidentifiedDeletion), Dn, LogDeleted, LdapConnectorConstants.RETRO_CHANGELOG_PLUGIN_DN),
            $"The deletion of {Dn} could not be identified: the changelog record carries no deleted entry, so the object stays in JIM. " +
            $"On 389 Directory Server, set {LogDeleted} to on on {Plugin} and restart the directory, " +
            "so that delete records carry the deleted entry; or run a Full Import, which detects deletions by absence.");

        // The accesslog.
        const string accesslog = "cn=accesslog";
        const string accesslogRemedy =
            "Run a Full Import, which also detects deletions by absence, or enable the accesslog overlay and grant the account read access to " + accesslog + "; " +
            "the LDAP Connector documentation, under Service Account Permissions, gives the access-control rule.";
        yield return Case(Ldap(nameof(LdapConnectorMessages.Accesslog_NotFoundForDeltaImport), accesslog),
            $"Changes cannot be detected: the directory provides no accesslog at {accesslog}, or none the account JIM connects as may read, " +
            "so additions, updates and deletions since the last import would go unnoticed. " + accesslogRemedy);
        yield return Case(Ldap(nameof(LdapConnectorMessages.Accesslog_RefusedForDeltaImport), accesslog, "insufficient access rights"),
            $"Changes cannot be detected: the directory refused to read {accesslog} (insufficient access rights), " +
            "so additions, updates and deletions since the last import would go unnoticed. " + accesslogRemedy);
        yield return Case(Ldap(nameof(LdapConnectorMessages.Accesslog_Undetermined), accesslog, Detail),
            $"JIM could not confirm that the account it connects as can read {accesslog}: {Detail}. " +
            "If it cannot, Delta Imports from this directory detect no changes.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Accesslog_UnidentifiedDeletion), Dn),
            $"The deletion of {Dn} could not be identified: the accesslog's record of it carries no reqEntryUUID, so the object stays in JIM. " +
            "Run a Full Import, which detects deletions by absence.");

        // Export failures.
        foreach (var (key, recipientType) in new[]
                 {
                     (nameof(LdapConnectorMessages.Export_SharedMailboxNeedsDisabledAccount), "SharedMailbox"),
                     (nameof(LdapConnectorMessages.Export_RoomMailboxNeedsDisabledAccount), "RoomMailbox"),
                     (nameof(LdapConnectorMessages.Export_EquipmentMailboxNeedsDisabledAccount), "EquipmentMailbox")
                 })
        {
            yield return Case(Ldap(key, flags),
                $"A {recipientType} must be created on a disabled account, but the Synchronisation Rule flows an enabled " +
                $"userAccountControl ({flags}). Flow a disabled value, or leave userAccountControl unset so Active Directory " +
                "creates the account disabled.");
        }

        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_CreateEmptyRdn), Dn), $"Cannot create object: Distinguished Name '{Dn}' contains empty RDN components.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_DeleteEmptyRdn), Dn), $"Cannot delete object: Distinguished Name '{Dn}' contains empty RDN components.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_DisableEmptyRdn), Dn), $"Cannot disable object: Distinguished Name '{Dn}' contains empty RDN components.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_RenameEmptyRdn), Dn), $"Cannot rename object: new Distinguished Name '{Dn}' contains empty RDN components.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_NoDisableMechanism)),
            "JIM has no built-in way to disable an account in this directory, so it was not disabled. Set the Connected System's " +
            "Disable Attribute and Disable Value, or change the export Synchronisation Rule's Deprovisioning Action to Delete or Disconnect.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_PlaceholderMemberRejected), "cn=placeholder", Dn,
                Ldap(nameof(LdapConnectorMessages.Setting_Group_Placeholder_Member_DN_Label))),
            $"Failed to add placeholder member 'cn=placeholder' to group '{Dn}'; " +
            "the directory may have referential integrity enabled. " +
            $"Update the '{LdapConnectorConstants.SETTING_GROUP_PLACEHOLDER_MEMBER_DN}' connector setting to point to an existing entry in the directory.");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_AccessDenied), Said),
            "The directory refused the change because the account JIM connects as does not have permission to make it " +
            "(insufficientAccessRights). Grant the Connected System's bind account the rights to create, modify, move " +
            "or delete this object and write its attributes, or narrow the Attribute Flows to what it may write. " +
            $"The directory said: {Said}");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_Refused), "ConstraintViolation", Said), $"The directory refused the change (ConstraintViolation): {Said}");
        yield return Case(Ldap(nameof(LdapConnectorMessages.Export_PasswordRequiredToEnable), Said),
            "Active Directory will not enable an account that has no password " +
            $"({LdapConnectorConstants.AD_ERROR_PASSWORD_RESTRICTIONS}). Give the provisioning Synchronisation Rule an " +
            "Initial Password, so that JIM holds the account disabled until the password is set and then enables it, or " +
            $"create the account disabled ({LdapConnectorConstants.UserAccountControlAttributeName} with ACCOUNTDISABLE, " +
            $"0x{LdapConnectorConstants.UAC_ACCOUNTDISABLE:X}, set). For an account that already exists, set a password on " +
            "it with the set-password action, enabling it there. If the Synchronisation Rule already has an Initial " +
            "Password, look under Operations > Passwords for one that expired or was cancelled before it was set. " +
            $"The directory said: {Said}");
    }

    private static TestCaseData Case(JimMessage message, string english) => new TestCaseData(message, english).SetArgDisplayNames(message.Key);

    [TestCaseSource(nameof(EnglishAsBefore))]
    public void Message_English_IsWhatTheConnectorWroteBefore(JimMessage message, string english)
    {
        Assert.That(message.ToEnglish(), Is.EqualTo(english));
    }

    [Test]
    public void Messages_InFrenchAndGerman_ReadInThoseLanguages()
    {
        var french = CultureInfo.GetCultureInfo("fr");
        var german = CultureInfo.GetCultureInfo("de");
        var create = Ldap(nameof(LdapConnectorMessages.Export_CreateEmptyRdn), Dn);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MessageRenderer.Render(create, french, french),
                Is.EqualTo($"Impossible de créer l’objet : le nom distinctif « {Dn} » contient des composants RDN vides."));
            Assert.That(MessageRenderer.Render(create, german, german),
                Is.EqualTo($"Objekt kann nicht erstellt werden: Der Distinguished Name „{Dn}“ enthält leere RDN-Komponenten."));
            Assert.That(MessageRenderer.Render(Ldap(nameof(LdapConnectorMessages.Import_QueryingRootDse)), french, french), Is.EqualTo("Interrogation du root DSE…"));
            Assert.That(MessageRenderer.Render(Ldap(nameof(LdapConnectorMessages.Export_PlaceholderMemberRejected), "cn=placeholder", Dn,
                    Ldap(nameof(LdapConnectorMessages.Setting_Group_Placeholder_Member_DN_Label))), french, french),
                Does.Contain("« DN du membre fictif des groupes »"));
            Assert.That(MessageRenderer.Render(Ldap(nameof(LdapConnectorMessages.Import_NoWatermarkFallback),
                    Ldap(nameof(LdapConnectorMessages.Partitions_List), "DC=a, DC=b", "DC=c")), french, french),
                Does.Contain("les partitions DC=a, DC=b et DC=c"));
        }
    }
}
