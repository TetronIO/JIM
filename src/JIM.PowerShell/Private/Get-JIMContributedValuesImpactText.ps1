# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Get-JIMContributedValuesImpactText {
    <#
    .SYNOPSIS
        Builds the impact sentence for a deletion that affects contributed Metaverse attribute values (#1537).

    .DESCRIPTION
        Turns a contributed-values summary (from the contributed-values-summary endpoints) into the sentence
        Remove-JIMSyncRule and Remove-JIMSyncRuleMapping include in their ShouldProcess confirmation text, so
        an administrator sees the impact of the deletion before agreeing to it. Returns nothing when the
        summary reports no contributed values (or when there is no summary), in which case the cmdlets fall
        back to their plain confirmation text.

    .PARAMETER Summary
        The contributed-values summary object: Attributes (per-attribute breakdown), TotalValues, TotalObjects and
        Holder (MetaverseObjects for an import rule, ConnectedSystemObjects for an export rule, whose counts are of
        Connected System Objects). For an export rule's deletion, ManagedObjects and ObjectsToHandOver (#3293) say how
        many Connected System Objects the rule manages and how many another export rule would take over.

    .PARAMETER KeepContributedValues
        The administrator chose to keep the values: the sentence warns that they remain in place with no
        provenance and can never be recalled, instead of describing the recall.

    .PARAMETER DeferredRecall
        The recall happens at the next synchronisation of the contributing system, Delta or Full (Attribute Flow mapping
        deletions) rather than via a queued Worker task (Synchronisation Rule deletions).

    .OUTPUTS
        The impact sentence as a string, or nothing when the summary reports no contributed values and no managed
        Connected System Objects.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        $Summary,

        [switch]$KeepContributedValues,

        [switch]$DeferredRecall
    )

    # An export rule's whole-rule summary also reports the Connected System Objects it manages (#3293): what becomes of them is
    # part of the impact even when the rule wrote no value to recall. Older servers do not send the property.
    $managed = 0
    $handedOver = 0
    if ($Summary -and $Summary.Holder -eq 'ConnectedSystemObjects' -and $Summary.PSObject.Properties['ManagedObjects']) {
        $managed = [int]$Summary.ManagedObjects
        if ($Summary.PSObject.Properties['ObjectsToHandOver']) {
            $handedOver = [Math]::Min([int]$Summary.ObjectsToHandOver, $managed)
        }
    }

    $hasValues = $Summary -and $Summary.TotalValues -and $Summary.TotalValues -gt 0
    if (-not $hasValues -and $managed -le 0) {
        return
    }

    # Invariant culture keeps the thousands separator deterministic wherever the module runs.
    $invariant = [System.Globalization.CultureInfo]::InvariantCulture
    $attributeCount = @($Summary.Attributes).Count.ToString('N0', $invariant)
    $objectCount = ([int]$Summary.TotalObjects).ToString('N0', $invariant)

    # An export rule's values are on the Connected System Objects it covers or manages (#2826, #3293): a recall clears them there, at
    # once, by a queued Worker task, so the deferred wording never applies. Objects it manages are handed to another export rule
    # where one covers them, whichever way the values go; the rest stay joined, managed by no export rule, and are never deprovisioned.
    if ($Summary.Holder -eq 'ConnectedSystemObjects') {
        $managedText = ''
        if ($managed -gt 0) {
            $unmanaged = $managed - $handedOver
            $parts = @()
            if ($handedOver -gt 0) {
                $parts += "$($handedOver.ToString('N0', $invariant)) Connected System Object(s) it manages will be handed to another export rule"
            }
            if ($unmanaged -gt 0) {
                $parts += "$($unmanaged.ToString('N0', $invariant)) Connected System Object(s) it manages will stay joined, managed by no export rule (not deprovisioned)"
            }
            $managedText = $parts -join '; '
        }

        if (-not $hasValues) {
            return $managedText
        }

        $accountCounts = "$attributeCount attribute(s) on $objectCount Connected System Object(s)"
        $valueText = if ($KeepContributedValues) {
            "$accountCounts will be KEPT, and JIM will no longer manage these values"
        }
        else {
            "$accountCounts will be cleared"
        }
        if ($managedText) {
            return "$valueText; $managedText"
        }
        return $valueText
    }

    $counts = "$attributeCount attribute(s) across $objectCount Metaverse Object(s)"

    if ($KeepContributedValues) {
        return "$counts will be KEPT with no provenance; nothing will ever recall these values"
    }

    if ($DeferredRecall) {
        return "$counts will be recalled at the next synchronisation of the contributing system, Delta or Full"
    }

    return "$counts will be recalled"
}
