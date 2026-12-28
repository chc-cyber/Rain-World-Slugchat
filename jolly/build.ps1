param([string]$GameRoot = $env:RAIN_WORLD_ROOT,
      [string]$OutputDirectory = (Join-Path $PSScriptRoot '../build/slugchat'))
$ErrorActionPreference = 'Stop'
if (-not $GameRoot) { throw 'Specify -GameRoot or set RAIN_WORLD_ROOT to your Rain World directory.' }
$managed = Join-Path $GameRoot 'RainWorld_Data/Managed'
$libs = 'mscorlib','System','System.Core','System.Runtime.Serialization','System.Xml','netstandard','UnityEngine','UnityEngine.CoreModule',
    'UnityEngine.InputLegacyModule','Assembly-CSharp','Assembly-CSharp-firstpass',
    'Unity.Mathematics','Rewired_Core' | ForEach-Object { Join-Path $managed "$_.dll" }
$libs += Join-Path $GameRoot 'BepInEx/core/BepInEx.dll'
$libs += Join-Path $GameRoot 'BepInEx/core/MonoMod.Utils.dll'
$libs += Join-Path $GameRoot 'BepInEx/core/Mono.Cecil.dll'
$libs += Join-Path $GameRoot 'BepInEx/plugins/HOOKS-Assembly-CSharp.dll'
$reference = foreach ($lib in $libs) {
    if (!(Test-Path -LiteralPath $lib)) { throw "Missing game dependency $lib" }
    "/reference:$lib"
}
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$plugins = Join-Path $OutputDirectory 'plugins'
New-Item -ItemType Directory -Path $plugins -Force | Out-Null
$sources = (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File).FullName
$target = Join-Path $plugins 'SlugchatJollyAiPreview.dll'
& $compiler /nologo /codepage:65001 /noconfig /nostdlib+ /target:library "/out:$target" @reference @sources
if ($LASTEXITCODE) { throw 'Native Jolly AI UI failed to compile' }
Get-FileHash -LiteralPath $target | Select-Object Hash,Path
