function Get-NativeBuildInputs($SourceRoot, $GameRoot, [switch]$Qa) {
    $managed = Join-Path $GameRoot 'RainWorld_Data/Managed'
    $core = Join-Path $GameRoot 'BepInEx/core'
    $plugins = Join-Path $GameRoot 'BepInEx/plugins'
    $framework = @('mscorlib','System','System.Core','System.Xml','System.Runtime.Serialization','netstandard')
    $dependencies = @('UnityEngine','UnityEngine.CoreModule','UnityEngine.IMGUIModule','Unity.Mathematics',
                      'UnityEngine.InputLegacyModule','UnityEngine.TextRenderingModule','Assembly-CSharp',
                      'Assembly-CSharp-firstpass','Rewired_Core') | ForEach-Object { Join-Path $managed "$_.dll" }
    $dependencies += @('BepInEx','MonoMod.Utils','Mono.Cecil') | ForEach-Object { Join-Path $core "$_.dll" }
    $dependencies += Join-Path $plugins 'HOOKS-Assembly-CSharp.dll'
    $references = foreach ($ref in @($framework | ForEach-Object { Join-Path $managed "$_.dll" }) + $dependencies) {
        if (!(Test-Path -LiteralPath $ref)) { throw "Missing game dependency: $ref" }
        "/reference:$ref"
    }
    $qaSources = if ($Qa) {
        '/define:SLUGCHAT_QA'
        (Get-ChildItem -Path (Join-Path $SourceRoot 'tools/qa/native/*.cs')).FullName
    }
    return @{
        Compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        Managed = $managed; Core = $core; Plugins = $plugins
        Dependencies = $dependencies; References = $references; QaSources = $qaSources
        Sources = (Get-ChildItem -Path (Join-Path $SourceRoot 'mod/*.cs')).FullName
    }
}
