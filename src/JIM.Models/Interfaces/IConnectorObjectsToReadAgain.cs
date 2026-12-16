// Copyright (c) Tetron Limited. All rights reserved.
// Licensed under the Tetron Commercial License. See LICENSE file in the project root.

namespace JIM.Models.Interfaces;

/// <summary>
/// Enables a Connector for an eventually consistent Connected System to read, on a Delta Import, each object that has an
/// exported change awaiting confirmation, whether or not the Connected System reports it as changed (#3224).
/// </summary>
/// <remarks>
/// <para>
/// A Delta Import returns what the Connected System reports as changed, and such a system reports a change once: when
/// the object then reads as it did before the change, nothing brings it back to a later Delta Import. JIM judges an
/// exported change at every import while it awaits confirmation, and a real read is a better judge than what JIM
/// already holds, so it names the objects to a Connector that declares an export settling window
/// (<see cref="IConnectorExportSettling"/>) and can read one object by its External ID.
/// </para>
/// <para>
/// JIM hands the objects once per Delta Import, before it opens the import connection, with nothing in the map when no
/// export awaits confirmation; never for a Full Import, which reads every object. What is handed holds for that run
/// only. The Connector reads each as it stands and returns it among the run's objects, with nothing to mark it out. An
/// object it cannot find is left out of the run, neither a failure nor a deletion: JIM then judges the change from what
/// it holds, as it does for a Connector that does not implement this interface. An object the Connected System reports
/// as changed in the same run is read once, not twice.
/// </para>
/// <para>
/// The cost is one read of each named object per Delta Import, for as long as its export awaits confirmation: until an
/// import confirms it, or the first import after the settling window reports it as not confirmed.
/// </para>
/// </remarks>
public interface IConnectorObjectsToReadAgain
{
    /// <summary>
    /// Hands the Connector the objects to read as well as those the Connected System reports as changed. Called once
    /// per Delta Import, before the import connection is opened, and holds for that run only.
    /// </summary>
    /// <param name="externalIdsByObjectType">The External ID of each object to read, as text, by the name of its
    /// Object Type. Only selected Object Types that have such an object are named, so the map is empty when no export
    /// awaits confirmation. Read-only, and unchanged for the run.</param>
    void SetObjectsToReadAgain(IReadOnlyDictionary<string, IReadOnlyList<string>> externalIdsByObjectType);
}
