param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data\Managed'
$output = Join-Path $PSScriptRoot 'dist\RailInspector'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$assemblies = @('mscorlib', 'System', 'System.Core', 'netstandard', 'Game',
    'Unity.Entities', 'Unity.Mathematics', 'Unity.Collections', 'UnityEngine.CoreModule',
    'Colossal.Core', 'Colossal.Localization', 'Colossal.Mathematics', 'Colossal.UI.Binding', 'Newtonsoft.Json')
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.dll"
Add-Type -Path "$PSHOME/Microsoft.CodeAnalysis.CSharp.dll"
$references = [Microsoft.CodeAnalysis.MetadataReference[]] @(foreach ($name in $assemblies) {
    [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile((Join-Path $managed "$name.dll"))
})
$sources = [Microsoft.CodeAnalysis.SyntaxTree[]] @(foreach ($file in 'Geometry.cs','RailInspector.cs','PairedTrackLanes.cs','PairedFindings.cs','Repairs.cs','GradePlanner.cs','ManualGrade.cs','ManualGradeSelection.cs','ManualGradeResult.cs','ManualRouteSpeed.cs','SpeedOverride.cs','CrossoverSpeed.cs','CrossoverMap.cs','LaneGradeRepair.cs','BendRepair.cs','BatchRepair.cs','MarkerOverlay.cs','Junctions.cs','NodeLabels.cs','BridgeDiagnostics.cs','MapPicking.cs','StationStops.cs','TramPerformance.cs','LineTrackSpeeds.cs','LineSpeedRules.cs') {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText((Join-Path $PSScriptRoot $file)))
})
$options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
$compiler = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create('RailInspector', $sources, $references,
    $options.WithDeterministic($true).WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release))
$stream = [IO.MemoryStream]::new()
try {
    $build = $compiler.Emit($stream)
    if (-not $build.Success) { throw ($build.Diagnostics -join [Environment]::NewLine) }
    [IO.File]::WriteAllBytes("$output/RailInspector.dll", $stream.ToArray())
} finally { $stream.Dispose() }
Copy-Item -LiteralPath "$PSScriptRoot\RailInspector.mjs","$PSScriptRoot\RailInspector.css","$PSScriptRoot\RailInspectorTrack.svg" -Destination $output -Force
Write-Output $output
