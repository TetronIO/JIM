# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Confirm-JIMAction {
    <#
    .SYNOPSIS
        Internal function deciding whether a cmdlet that supports -WhatIf and -Confirm should act.

    .DESCRIPTION
        Every cmdlet that changes something decides here, and never by calling ShouldProcess itself, for two reasons.

        A module function does not see the scope it is called from. PowerShell gives a script run with -WhatIf or
        -Confirm a $WhatIfPreference or $ConfirmPreference of its own, and a cmdlet that calls ShouldProcess misses
        both, so a script's dry run would change JIM for real. This function reads the caller's.

        And a cmdlet that writes "if ($Force -or $PSCmdlet.ShouldProcess(...))" never consults ShouldProcess once
        -Force is given, so "-WhatIf -Force" carries the action out instead of describing it: on Reset-JIMSystem,
        that is a factory reset.

        -WhatIf, from the cmdlet or the caller's preference, only ever previews. Otherwise -Confirm on the cmdlet
        decides whether to ask, then -Force, which does not ask, then the caller's $ConfirmPreference against the
        cmdlet's ConfirmImpact. An explicit -WhatIf:$false or -Confirm:$false overrides the preference, as it does on
        any cmdlet.

    .PARAMETER Cmdlet
        The calling cmdlet's $PSCmdlet.

    .PARAMETER Target
        What the action is performed on, as ShouldProcess names it.

    .PARAMETER Action
        What is done to it, as ShouldProcess names it.

    .PARAMETER Force
        The calling cmdlet's -Force, if it has one.

    .OUTPUTS
        $true if the cmdlet should carry the action out; otherwise $false.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [System.Management.Automation.PSCmdlet]$Cmdlet,

        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Target,

        [Parameter(Mandatory)]
        [string]$Action,

        [switch]$Force
    )

    # -WhatIf on the cmdlet decides, whichever way it was given. Otherwise $WhatIfPreference does, and it has to be read
    # twice, because a module function does not see the scope it is called from: $WhatIfPreference here is the module's
    # view of it (the session's value), and GetVariableValue reads the calling script's own.
    $bound = $Cmdlet.MyInvocation.BoundParameters
    $whatIf = if ($bound.ContainsKey('WhatIf')) {
        [bool]$bound['WhatIf']
    }
    else {
        [bool]$WhatIfPreference -or [bool]$Cmdlet.GetVariableValue('WhatIfPreference')
    }

    # An explicit -Confirm is already ShouldProcess's to act on. Without one, -Force answers the prompt, and otherwise
    # the caller's $ConfirmPreference applies.
    if (-not $bound.ContainsKey('Confirm')) {
        $ConfirmPreference = if ($Force) { 'None' } else { $Cmdlet.GetVariableValue('ConfirmPreference') }
    }

    # ShouldProcess reads both preferences from here.
    $WhatIfPreference = $whatIf
    $Cmdlet.ShouldProcess($Target, $Action)
}
