// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Interfaces;

/// <summary>
/// Connectors for an eventually consistent Connected System implement this interface to declare how long that system can
/// take to show a change it accepted (#3210). Such a system answers an import from replicas that can lag behind the
/// write, so an import run soon after an export can return the values from before the change, and can do so for one
/// object and not another.
/// <para>
/// JIM reads the declaration when a confirming import judges what was exported. An exported change the import does not
/// show, last exported less than the window before the import began reading, is held: it stays awaiting confirmation,
/// is not sent again, and is not reported as a warning; the object's Run Profile Execution Item says so, as information.
/// The same holds for an object JIM created that an import which read every object does not list: where the Create was
/// last sent less than the window before the import began reading, it is held and stated, not marked for retry.
/// Once the window has passed, a change the import still does not show is reported and sent again, as it is for every
/// Connector. A change is never given up on (#2119).
/// </para>
/// <para>
/// Every import of such a Connected System judges every change it holds, whether or not it returns the object (#3224):
/// a Full Import compares the object again even when it is answered as it was last time, and a change on an object the
/// import did not return is held inside the window and reported after it, from what JIM holds. A Connector that can read
/// one object by its External ID should also implement <see cref="IConnectorObjectsToReadAgain"/>, so a Delta Import
/// reads each such object and the change is judged, and can be confirmed, from a real read.
/// </para>
/// <para>
/// A Connector that does not implement this interface declares no window, and its exports are judged at the first
/// import after them. Declare a window only for a system documented to be eventually consistent, and keep it as short
/// as that system's own guidance allows: a real mismatch is reported one window later than it would be with none.
/// </para>
/// <para>
/// The declaration is also copied onto the Connector's <see cref="Staging.ConnectorDefinition"/> with its capability
/// flags (<see cref="Staging.ConnectorCapabilityMirror"/>, #3217), at every startup, so that the Connector's page, the
/// REST API and a configuration snapshot show it. That copy is for people to read: an import and a synchronisation ask
/// the Connector itself.
/// </para>
/// </summary>
public interface IConnectorExportSettling
{
    /// <summary>
    /// How long after an export the Connected System can still answer an import with the values from before it, or leave
    /// an object it has just created out of a list, or null when it cannot (the same as not implementing the interface).
    /// A zero or negative duration is treated as null.
    /// </summary>
    public TimeSpan? ExportSettlingWindow { get; }
}
