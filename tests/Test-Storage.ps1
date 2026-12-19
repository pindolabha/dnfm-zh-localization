#Requires -Version 7.0
# Supply -SecondRoot on a different drive to exercise cross-volume publishing.
param([string] $SecondRoot = [IO.Path]::GetTempPath())

$ErrorActionPreference = 'Stop'
$tools = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools'
$publish = Join-Path $tools 'Publish-BuildFile.ps1'
$root = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$other = (Resolve-Path -LiteralPath $SecondRoot).ProviderPath
$fixture = 'dnfm-path-test-' + [guid]::NewGuid().ToString('N')
$created = @()
try {
    foreach ($base in @($root, $other) | Select-Object -Unique) {
        $dir = Join-Path $base $fixture
        if ($created -contains $dir) { continue }
        $created += (New-Item -ItemType Directory -Path $dir).FullName
    }
    $project = $created[0]
    $storage = Join-Path $project '开发 资料'
    $tempTools = [IO.Directory]::CreateDirectory((Join-Path $project 'tools'))
    $resolver = Join-Path $tempTools.FullName 'Resolve-Storage.ps1'
    Copy-Item -LiteralPath (Join-Path $tools 'Resolve-Storage.ps1') -Destination $resolver
    $settings = Join-Path $project 'settings.json'
    if ((& $resolver).Workspace -ne $project) { throw 'Missing settings should use the checkout' }
    [IO.File]::WriteAllText($settings, '{"gameRoot":"E:/Games/DNFM"}')
    if ((& $resolver).Workspace -ne $project) { throw 'Legacy settings changed' }
    [IO.File]::WriteAllText($settings, '{"storageRoot":"relative"}')
    try { & $resolver; throw 'Relative storage root accepted' }
    catch { if ($_.Exception.Message -notlike 'storageRoot*absolute*') { throw } }
    [IO.File]::WriteAllText($settings, (@{storageRoot=$storage} | ConvertTo-Json))
    $layout = & $resolver
    if ($layout.Workspace -ne (Join-Path $storage 'workspace') -or
        $layout.App -ne (Join-Path $storage 'app') -or
        $layout.Releases -ne (Join-Path $storage 'releases')) { throw 'Wrong layout' }

    foreach ($dir in $created) {
        $source = Join-Path $project 'candidate'
        $target = Join-Path $dir 'installed'
        $backup = Join-Path $project 'previous'
        [IO.File]::WriteAllText($source, 'original')
        & $publish -Source $source -Destination $target
        [IO.File]::WriteAllText($source, 'new')
        try { & $publish -Source $source -Destination $target; throw 'Unexpected overwrite' }
        catch [IO.IOException] { }
        if ([IO.File]::ReadAllText($target) -ne 'original') { throw 'Changed existing release' }
        & $publish -Source $source -Destination $target -Replace -Backup $backup
        if ([IO.File]::ReadAllText($backup) -ne 'original' -or
            [IO.File]::ReadAllText($target) -ne 'new') { throw 'Replace or backup failed' }
        & $publish -Source $backup -Destination $target -Replace
        if ([IO.File]::ReadAllText($target) -ne 'original') { throw 'Rollback failed' }
        if (Get-ChildItem -LiteralPath $dir -Force -Filter '.dnfm-publish-*') { throw 'Temporary files remain' }
        "Passed publication and rollback from $([IO.Path]::GetPathRoot($source)) to $([IO.Path]::GetPathRoot($target))"
    }
    'Passed default, legacy, invalid and external workspace settings.'
} finally {
    foreach ($dir in $created) {
        $item = Get-Item -LiteralPath $dir -Force
        if ($item.Name -eq $fixture -and $item.FullName -eq $dir -and
            $item.FullName -in @((Join-Path $root $fixture), (Join-Path $other $fixture)) -and
            !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $item.FullName -Recurse -Force
        }
    }
}
