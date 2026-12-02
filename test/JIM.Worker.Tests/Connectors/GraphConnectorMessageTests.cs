// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

using System.Globalization;
using JIM.Connectors.Graph;
using JIM.Connectors.Resources;
using JIM.Models.Localisation;

namespace JIM.Worker.Tests.Connectors;

/// <summary>
/// The Microsoft Entra ID Connector's words to an administrator moved into its catalogue (#3103). Each message's English
/// must be exactly the text the Connector wrote before, built here from the same values, so the REST API, logs and
/// integration scenarios read as they did; and it must read in French and German.
/// </summary>
[TestFixture]
public class GraphConnectorMessageTests
{
    private const string Said = "Insufficient privileges to complete the operation.";

    private static JimMessage Graph(string key, params MessageArgument[] arguments) => GraphText.Of(key, arguments);

    private static JimMessage Users => GraphText.Collection(isUser: true);

    private static JimMessage Groups => GraphText.Collection(isUser: false);

    private static IEnumerable<TestCaseData> EnglishAsBefore()
    {
        // Narration, for each collection the old text named by its plural.
        foreach (var (collection, name) in new[] { (Users, "users"), (Groups, "groups") })
        {
            yield return Case(Graph(nameof(GraphConnectorMessages.Import_PreparingCollection), collection), $"Preparing to read {name}...");
            yield return Case(Graph(nameof(GraphConnectorMessages.Import_FetchingCollection), collection), $"Fetching {name}...");
            yield return Case(Graph(nameof(GraphConnectorMessages.Import_ReadingChanges), collection), $"Reading changes to {name}...");
            yield return Case(Graph(nameof(GraphConnectorMessages.Import_FetchingChanged), collection), $"Fetching changed {name}...");
        }

        yield return Case(Graph(nameof(GraphConnectorMessages.Import_Preparing)), "Preparing to read from Microsoft Entra ID...");
        yield return Case(Graph(nameof(GraphConnectorMessages.Import_ReadingChangesPage), Groups, 1234), $"Reading changes to groups (page {1234:N0})...");

        // Why a Delta Import read every object, and the sentence that follows it.
        const string readEverythingInstead =
            "Every object was read instead, and an object JIM holds that Microsoft Entra ID no longer has is marked as deleted, within this Run Profile's deletion limits.";
        yield return Case(Graph(nameof(GraphConnectorMessages.Import_FellBack), Graph(nameof(GraphConnectorMessages.Import_NoDeltaLink), Users)),
            "Delta Import was requested, but there is no delta link for users to read their changes from: no Full Import has read them since they were selected. " + readEverythingInstead);
        yield return Case(Graph(nameof(GraphConnectorMessages.Import_SelectionChanged), Groups),
            "The selected attributes of groups, or the Connector's permission to read hidden group membership, have changed since the last Full Import, " +
            "and Microsoft Graph reports changes only to what was read then.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Import_SourceOfAuthoritySwitched), Users),
            "The Source of Authority of some users has been switched between Active Directory and Entra ID since the last import, or tracking it was turned on or off, " +
            "which Microsoft Graph's changes do not report, so every one is read to bring its sourceOfAuthority up to date.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Import_DeltaLinkRefused), Users, "syncStateNotFound"),
            "Microsoft Graph no longer honours the delta link for users (syncStateNotFound). " +
            "A link expires after seven days without use, and Graph can also ask for every object to be read again after maintenance on the tenant; " +
            "run a Delta Import at least weekly to keep the link alive.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Import_SourceOfAuthorityUnreadable),
                Graph(nameof(GraphConnectorMessages.Setting_Track_Source_of_Authority_Changes_Label)), Groups, "HTTP 403", "Group-OnPremisesSyncBehavior.ReadWrite.All"),
            "Track Source of Authority Changes is on, but Microsoft Graph would not say which synchronised groups have had their Source of Authority switched to Entra ID (HTTP 403), " +
            "so a switched one reads as onPremisesDirectory. Grant the Group-OnPremisesSyncBehavior.ReadWrite.All application permission, or turn the setting off.");
        yield return Case(GraphText.Joined(GraphText.Verbatim("One."), GraphText.Verbatim("Two.")), "One. Two.");

        // Export failures before anything is sent.
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_NotUserOrGroup), "Device"),
            "The Microsoft Entra ID Connector writes users and groups; this change is for 'Device'.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_NotUserOrGroup), Graph(nameof(GraphConnectorMessages.Export_UnknownObjectType))),
            "The Microsoft Entra ID Connector writes users and groups; this change is for 'an unknown Object Type'.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_NoExternalId)),
            "The Connected System Object has no External ID, so the Microsoft Entra ID object it stands for cannot be found. Import it before exporting changes to it.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_PartiallyLoaded), "Not every value of members was loaded."),
            "A multi-valued attribute could not be written: Microsoft Graph replaces such a value whole, and JIM did not load every value the object holds. Not every value of members was loaded.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_GroupCannotBeDisabled)),
            "A group cannot be disabled in Microsoft Entra ID, so it was left as it is. Change the export Synchronisation Rule for " +
            "groups to deprovision with Delete or Disconnect.");

        // Export failures after Graph answered, for each object type.
        foreach (var (isUser, singular) in new[] { (true, "user"), (false, "group") })
        {
            string Key(string user, string group) => isUser ? user : group;

            yield return Case(Graph(Key(nameof(GraphConnectorMessages.Export_CreatedUserWithoutId), nameof(GraphConnectorMessages.Export_CreatedGroupWithoutId))),
                $"Microsoft Graph created the {singular} but did not return its id.");
            yield return Case(Graph(Key(nameof(GraphConnectorMessages.Export_MoreUserChangesFailed), nameof(GraphConnectorMessages.Export_MoreGroupChangesFailed)), GraphText.Verbatim("First."), 2),
                $"First. ({2:N0} more change(s) to this {singular} also failed.)");

            foreach (var (user, group, action) in new[]
                     {
                         (nameof(GraphConnectorMessages.Action_ReadEarlierCreatedUser), nameof(GraphConnectorMessages.Action_ReadEarlierCreatedGroup), $"read the {singular} an earlier Create made, to avoid making another"),
                         (nameof(GraphConnectorMessages.Action_CreateUser), nameof(GraphConnectorMessages.Action_CreateGroup), $"create the {singular}"),
                         (nameof(GraphConnectorMessages.Action_UpdateUser), nameof(GraphConnectorMessages.Action_UpdateGroup), $"update the {singular}"),
                         (nameof(GraphConnectorMessages.Action_DeleteUser), nameof(GraphConnectorMessages.Action_DeleteGroup), $"delete the {singular}")
                     })
            {
                yield return Case(Graph(nameof(GraphConnectorMessages.Export_Refused), Graph(Key(user, group)), "404"), $"Microsoft Graph refused to {action} (HTTP 404).");
            }
        }

        yield return Case(Graph(nameof(GraphConnectorMessages.Export_CannotListMembers), "Forbidden."),
            "Every member was to be removed, but Microsoft Graph would not list them: Forbidden.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_CannotListOwners), "Forbidden."),
            "Every owner was to be removed, but Microsoft Graph would not list them: Forbidden.");

        // Every action, and every shape of the refusal around one.
        var actions = new (JimMessage Message, string English)[]
        {
            (Graph(nameof(GraphConnectorMessages.Action_DisableUser)), "disable the user"),
            (Graph(nameof(GraphConnectorMessages.Action_SetManager), "a1b2"), "set the user's manager to a1b2"),
            (Graph(nameof(GraphConnectorMessages.Action_RemoveManager)), "remove the user's manager"),
            (Graph(nameof(GraphConnectorMessages.Action_AddMember), "a1b2"), "add a1b2 to the group's members"),
            (Graph(nameof(GraphConnectorMessages.Action_AddOwner), "a1b2"), "add a1b2 to the group's owners"),
            (Graph(nameof(GraphConnectorMessages.Action_AddMembers), "20"), "add 20 members to the group"),
            (Graph(nameof(GraphConnectorMessages.Action_AddOwners), "20"), "add 20 owners to the group"),
            (Graph(nameof(GraphConnectorMessages.Action_RemoveMember), "a1b2"), "remove a1b2 from the group's members"),
            (Graph(nameof(GraphConnectorMessages.Action_RemoveOwner), "a1b2"), "remove a1b2 from the group's owners")
        };
        foreach (var (action, english) in actions)
            yield return Case(Graph(nameof(GraphConnectorMessages.Export_Refused), action, "400"), $"Microsoft Graph refused to {english} (HTTP 400).");

        var refused = Graph(nameof(GraphConnectorMessages.Export_RefusedWithCodeAndMessage), Graph(nameof(GraphConnectorMessages.Action_UpdateUser)), "403", "Authorization_RequestDenied", Said);
        const string refusedEnglish = "Microsoft Graph refused to update the user (HTTP 403, Authorization_RequestDenied): " + Said;
        yield return Case(refused, refusedEnglish);
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_RefusedWithCode), Graph(nameof(GraphConnectorMessages.Action_UpdateUser)), "403", "Authorization_RequestDenied"),
            "Microsoft Graph refused to update the user (HTTP 403, Authorization_RequestDenied).");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_RefusedWithMessage), Graph(nameof(GraphConnectorMessages.Action_UpdateUser)), "403", Said),
            "Microsoft Graph refused to update the user (HTTP 403): " + Said);
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_RefusedAccessDenied), refused),
            refusedEnglish + " Grant the app registration the permission this change needs.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_RefusedOnPremisesMastered), refused),
            refusedEnglish + " The object is synchronised from on-premises Active Directory, which owns this attribute. Write it there instead, " +
            "or scope the export Synchronisation Rule, on the Metaverse Attribute that holds sourceOfAuthority, so it writes only to cloud objects.");
        yield return Case(Graph(nameof(GraphConnectorMessages.Export_NoAnswer), Graph(nameof(GraphConnectorMessages.Action_CreateGroup)), "The request timed out."),
            "Microsoft Graph did not answer the request to create the group: The request timed out.");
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
        var deleteGroup = Graph(nameof(GraphConnectorMessages.Export_Refused), Graph(nameof(GraphConnectorMessages.Action_DeleteGroup)), "404");
        var fetchingUsers = Graph(nameof(GraphConnectorMessages.Import_FetchingCollection), Users);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MessageRenderer.Render(deleteGroup, french, french), Is.EqualTo("Microsoft Graph a refusé la suppression du groupe (HTTP 404)."));
            Assert.That(MessageRenderer.Render(deleteGroup, german, german), Is.EqualTo("Microsoft Graph hat das Löschen der Gruppe abgelehnt (HTTP 404)."));
            Assert.That(MessageRenderer.Render(fetchingUsers, french, french), Is.EqualTo("Récupération des utilisateurs…"));
            Assert.That(MessageRenderer.Render(fetchingUsers, german, german), Is.EqualTo("Benutzer werden abgerufen…"));
        }
    }
}
