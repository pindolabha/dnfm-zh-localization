#Requires -Version 7.0
# A verified candidate may be built on a different volume from its destination.
# Make the final rename local, so a failed transfer never exposes a partial file.
param(
    [Parameter(Mandatory)] [string] $Source,
    [Parameter(Mandatory)] [string] $Destination,
    [switch] $Replace,
    [string] $Backup
)

$ErrorActionPreference = 'Stop'
if ($Backup -and !$Replace) { throw 'A backup requires -Replace.' }
$Source = (Resolve-Path -LiteralPath $Source).ProviderPath
$Destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$drive = [IO.Path]::GetPathRoot($Destination)
$stage = $Source
$previous = [System.Management.Automation.Language.NullString]::Value
try {
    if ([IO.Path]::GetPathRoot($Source) -ne $drive) {
        $stage = Join-Path (Split-Path -Parent $Destination) ('.dnfm-publish-' + [guid]::NewGuid() + '.tmp')
        [IO.File]::Copy($Source, $stage)
        if ((Get-FileHash -LiteralPath $stage).Hash -ne (Get-FileHash -LiteralPath $Source).Hash) {
            throw "Staged file differs from $Source"
        }
    }
    if ($Backup) {
        $Backup = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Backup)
        if ([IO.Path]::GetPathRoot($Backup) -eq $drive) {
            $previous = $Backup
        } else {
            [IO.File]::Copy($Destination, $Backup)
        }
    }
    if ($Replace) { [IO.File]::Replace($stage, $Destination, $previous) }
    else { [IO.File]::Move($stage, $Destination) }
} finally {
    if ($stage -ne $Source -and [IO.File]::Exists($stage)) {
        Remove-Item -LiteralPath $stage -Force
    }
}
