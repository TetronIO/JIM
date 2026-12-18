// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Activities;

public enum ActivityTargetOperationType
{
    Create = 0,
    Read = 1,
    Update = 2,
    Delete = 3,
    /// <summary>
    /// Intended for clearing all objects from a Connected System.
    /// </summary>
    Clear = 4,
    /// <summary>
    /// Intended for executing a Data Generation Template.
    /// </summary>
    Execute = 5,
    /// <summary>
    /// Relates to Connected Systems.
    /// </summary>
    ImportHierarchy = 6,
    /// <summary>
    /// Relates to Connected Systems.
    /// </summary>
    ImportSchema = 7,
    /// <summary>
    /// Reverts a Service Setting to its default value.
    /// </summary>
    Revert = 8,
    /// <summary>
    /// Records a system-wide factory reset (wipe of all customer data and configuration).
    /// </summary>
    Reset = 9,
    /// <summary>
    /// An authentication event (interactive sign-in or API key authentication); used with
    /// <see cref="ActivityTargetType.Authentication"/> security audit event Activities.
    /// </summary>
    Authenticate = 10,
    /// <summary>
    /// A read-only evaluation of a configuration change that has not been made: what it *would* do (#827). Distinct
    /// from <see cref="Read"/> and emphatically not <see cref="Update"/>, because the Activity list is where an
    /// administrator establishes what was actually done to the system, and a preview must never be mistaken for the
    /// change it was previewing.
    /// </summary>
    Preview = 11,
    /// <summary>
    /// Sets the password on a single Connected System Object. Used with
    /// <see cref="ActivityTargetType.ConnectedSystemObject"/>. The Activity records that a password was set and
    /// what the target said about it, never the password itself.
    /// </summary>
    SetPassword = 12,
    /// <summary>
    /// The data-removal task of the schema refresh decision's "Apply and Remove" option (#1485): Connected
    /// System Objects of removed Object Types marked Obsolete and stored values of removed attributes deleted,
    /// executed by the worker under this Activity with per-object results.
    /// </summary>
    SchemaRefreshRemoval = 13,

    /// <summary>
    /// An administrator asked JIM to attempt queued password changes again, having fixed whatever stopped them
    /// (#1119, requirement 22).
    /// </summary>
    RetryPasswordDelivery = 14,

    /// <summary>
    /// An administrator stopped queued password changes being delivered (#1119, requirement 22).
    /// </summary>
    CancelPasswordDelivery = 15,

    /// <summary>
    /// Reads a Connected System's objects to find out which auxiliary classes they carry (#492). Used with
    /// <see cref="ActivityTargetType.ConnectedSystem"/>. Distinct from <see cref="ImportSchema"/> because it reads
    /// objects rather than schema, and changes nothing: what it finds is recorded as suggestions an administrator
    /// may act on, never as configuration.
    /// </summary>
    DiscoverAuxiliaryClasses = 16,

    /// <summary>
    /// The queued recall of what an export Attribute Flow wrote to the Connected System Objects its Synchronisation Rule covers,
    /// after the Attribute Flow was removed with Recall chosen (#2826): the worker clears those values from each object, except
    /// any another rule still writes. Used with <see cref="ActivityTargetType.SynchronisationRule"/>, as a child of the
    /// Activity that removed the Attribute Flow. A Synchronisation Rule deleted with Recall is recorded as its
    /// <see cref="Delete"/> Activity, which holds the recall's items.
    /// </summary>
    RecallAttributeValues = 17,

    /// <summary>
    /// A Connected System deletion running as Synchronised Deprovisioning (#809): every Connected System
    /// Object processed through the synchronisation engine's obsoletion semantics (attribute recall with
    /// surviving-contributor re-election, Metaverse Object deletion rules, Pending Export staging), a
    /// by-provenance residue pass, then the deletion itself. Used with
    /// <see cref="ActivityTargetType.ConnectedSystem"/>. Distinct from <see cref="Delete"/> so the audit
    /// trail shows which deletion mode ran (the PRD's auditability requirement).
    /// </summary>
    Deprovision = 18,

    /// <summary>
    /// "Start again" on a generated mapping (Unique Value Generation, #242): moves a generated Sequence
    /// mapping's target attribute counter back to the mapping's configured start value. Used with
    /// <see cref="ActivityTargetType.SynchronisationRule"/>. Distinct from <see cref="Reset"/>, which is
    /// reserved for a system-wide factory reset; conflating the two would make a per-mapping counter move
    /// indistinguishable, in the Activity list, from wiping the whole system.
    /// </summary>
    RestartGeneratedValues = 19,

    /// <summary>
    /// "Allow the rename" on a generated value held for a decision (Unique Value Generation, #242, release 4): an
    /// administrator authorised JIM to choose the next free value at the next export and apply it everywhere, renaming
    /// the account that holds the current one. Used with <see cref="ActivityTargetType.MetaverseObject"/> for a
    /// Metaverse attribute's value, or <see cref="ActivityTargetType.ConnectedSystemObject"/> for an export-mode value.
    /// </summary>
    AllowGeneratedValueRename = 20,

    /// <summary>
    /// "Try again" on a generated value held for a decision (Unique Value Generation, #242, release 4): an administrator
    /// released the held export so the next export run tries the same value again. Same target types as
    /// <see cref="AllowGeneratedValueRename"/>.
    /// </summary>
    RetryGeneratedValue = 21,

    /// <summary>
    /// A SCIM client's requests to a Connected System's SCIM 2.0 Service Provider endpoint within one window. Used
    /// with <see cref="ActivityTargetType.ScimRequests"/>.
    /// </summary>
    Receive = 22,

    /// <summary>
    /// Makes a directory account the Exchange recipient its Synchronisation Rule declares (#2021): enabling it as a
    /// recipient, or updating its alias and addresses. Used with <see cref="ActivityTargetType.ExchangeRecipient"/>,
    /// the way <see cref="SetPassword"/> is used with a password.
    /// </summary>
    SetExchangeRecipient = 23,

    /// <summary>
    /// The Exchange delivery lane dropped a queued Exchange change without asking Exchange, because it was no longer
    /// owed: the account or the Synchronisation Rule that declared it was removed, or the account's declaration moved
    /// on (#2021). Used with <see cref="ActivityTargetType.ExchangeRecipient"/>, as a child of the change's Activity.
    /// </summary>
    WithdrawExchangeRecipient = 24,

    /// <summary>
    /// A newer declared state for the same account replaced a queued Exchange change before it was delivered (#2021).
    /// Used with <see cref="ActivityTargetType.ExchangeRecipient"/>, as a child of the replaced change's Activity; the
    /// newer state has an Activity of its own.
    /// </summary>
    ReplaceExchangeRecipient = 25,

    /// <summary>
    /// An administrator asked JIM to attempt queued Exchange changes again, having fixed whatever stopped them (#2021),
    /// as <see cref="RetryPasswordDelivery"/> does for passwords.
    /// </summary>
    RetryExchangeRecipient = 26,

    /// <summary>
    /// An administrator paused synchronisation (#1619). Used with <see cref="ActivityTargetType.Synchronisation"/>.
    /// </summary>
    Pause = 27,

    /// <summary>
    /// An administrator resumed synchronisation (#1619). Used with <see cref="ActivityTargetType.Synchronisation"/>.
    /// </summary>
    Resume = 28,

    /// <summary>
    /// A request to start a Run Profile or a Schedule was refused because synchronisation was paused and the request did not
    /// say to run while paused (#1619). Used with <see cref="ActivityTargetType.Synchronisation"/>. One Activity is recorded
    /// per pause, initiator and target, counting the refusals, so a client that retries does not record one row per attempt.
    /// </summary>
    RefuseRun = 29
}
