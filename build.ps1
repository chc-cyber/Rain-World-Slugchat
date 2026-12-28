param([string]$GameRoot = $env:RAIN_WORLD_ROOT,
      [string]$OutputDirectory,
      [switch]$Qa,
      [switch]$CoreOnly)
$ErrorActionPreference = 'Stop'
if (-not $GameRoot) { throw 'Specify -GameRoot or set RAIN_WORLD_ROOT to your Rain World directory.' }
. (Join-Path $PSScriptRoot 'tools/qa/NativeBuild.ps1')
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $PSScriptRoot $(if ($Qa) { 'build\slugchat-qa' } else { 'build\slugchat' })
}
$output = $OutputDirectory
$plugins = Join-Path $output 'plugins'
New-Item -ItemType Directory -Force -Path $plugins | Out-Null
$inputs = Get-NativeBuildInputs $PSScriptRoot $GameRoot -Qa:$Qa
$compileArgs = $inputs.References + $inputs.Sources + $inputs.QaSources
$dll = Join-Path (Resolve-Path -LiteralPath $plugins).Path 'Slugchat.dll'
& $inputs.Compiler /nologo /codepage:65001 /noconfig /nostdlib+ /target:library /optimize+ "/out:$dll" @compileArgs
if ($LASTEXITCODE) { throw 'Slugchat compilation failed' }

# Unity's reference assembly can expose System.Type on this IMGUI call with
# an older core-library scope than the game's runtime uses.
Add-Type -Path (Join-Path $GameRoot 'BepInEx\core\Mono.Cecil.dll')
$module = [Mono.Cecil.ModuleDefinition]::ReadModule($dll)
$normalized = "$dll.$([Guid]::NewGuid().ToString('N')).normalized"
try {
    $keyboardState = $module.GetMemberReferences() | Where-Object {
        $_ -is [Mono.Cecil.MethodReference] -and $_.DeclaringType.FullName -eq 'UnityEngine.GUIUtility' -and
        $_.Name -eq 'GetStateObject' -and $_.Parameters.Count -eq 2 -and
        $_.Parameters[0].ParameterType.FullName -eq 'System.Type' -and
        $_.Parameters[0].ParameterType.Scope.FullName -ne $module.TypeSystem.CoreLibrary.FullName
    }
    if ($keyboardState) {
        foreach ($method in $keyboardState) {
            $method.Parameters[0].ParameterType = [Mono.Cecil.TypeReference]::new('System', 'Type', $module, $module.TypeSystem.CoreLibrary)
        }
        $module.Write($normalized)
    }
} finally { $module.Dispose() }
if (Test-Path -LiteralPath $normalized) {
    [IO.File]::Replace($normalized, $dll, [System.Management.Automation.Language.NullString]::Value)
}
if (!$CoreOnly) {
    & "$PSScriptRoot/jolly/build.ps1" -GameRoot $GameRoot -OutputDirectory $output | Out-Null
}
Copy-Item -LiteralPath "$PSScriptRoot\mod\modinfo.json" -Destination $output
Write-Output $output
