# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.

function Confirm-JIMAction {
    <#
    .SYNOPSIS
        Internal function deciding whether a cmdlet that supports -WhatIf, -Confirm and -Force should act.

    .DESCRIPTION
        -Force answers the confirmation prompt; it never overrides -WhatIf, which must only ever preview.

        A cmdlet that writes "if ($Force -or $PSCmdlet.ShouldProcess(...))" never consults ShouldProcess once
        -Force is given, so "-WhatIf -Force" carries the action out instead of describing it: on Reset-JIMSystem,
        that is a factory reset. This function is the one place a cmdlet combines the two. Under -WhatIf, or a
        $WhatIfPreference the caller or the session set, it returns ShouldProcess's answer, which writes the "What if"
        line and is false. Otherwise -Force returns true without prompting, and without -Force ShouldProcess decides as
        usual. An explicit -WhatIf:$false on the cmdlet overrides the preference, as it does on any cmdlet.

    .PARAMETER Cmdlet
        The calling cmdlet's $PSCmdlet.

    .PARAMETER Target
        What the action is performed on, as ShouldProcess names it.

    .PARAMETER Action
        What is done to it, as ShouldProcess names it.

    .PARAMETER Force
        The calling cmdlet's -Force.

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

    if ($Force -and -not $whatIf) {
        return $true
    }

    # ShouldProcess does not see the calling script's preference either, and would prompt or act; it reads this one.
    $WhatIfPreference = $whatIf
    $Cmdlet.ShouldProcess($Target, $Action)
}
