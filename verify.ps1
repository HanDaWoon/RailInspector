param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data\Managed'
foreach ($name in 'Unity.Mathematics','Colossal.Mathematics','Unity.Entities','Colossal.Core','Colossal.Localization','Colossal.UI.Binding','UnityEngine.CoreModule','Game') {
    [void][Reflection.Assembly]::LoadFrom("$managed\$name.dll")
}
$rail = [Reflection.Assembly]::LoadFrom("$PSScriptRoot\dist\RailInspector\RailInspector.dll")
$system = $rail.GetType('RailInspector.InspectionSystem', $true)
$geometry = $rail.GetType('RailInspector.Geometry', $true)
$parallel = $system.GetMethod('ParallelTracks', [Reflection.BindingFlags]'Static, NonPublic')
$paired = $system.GetMethod('JoinsParallelMains', [Reflection.BindingFlags]'Static, NonPublic')
function Point([float]$x, [float]$z) { [Unity.Mathematics.float2]::new($x, $z) }
function Vertex([float]$x, [float]$y, [float]$z) { [Unity.Mathematics.float3]::new($x, $y, $z) }
function Check([string]$case, [bool]$pass) {
    if (!$pass) { throw "Failed: $case" }
    Write-Output "PASS $case"
}
function CheckLayout($method, [string]$case, [bool]$expected, [object[]]$points) {
    Check $case ($expected -eq $method.Invoke($null, $points))
}
$usesKorean = $system.GetMethod('UsesKorean', [Reflection.BindingFlags]'Static, NonPublic')
foreach ($locale in 'ko','ko-KR','ko_kr') {
    Check "Korean labels for $locale" ($usesKorean.Invoke($null, @($locale)))
}
foreach ($locale in 'en-US','fr-FR','kok-IN','') {
    Check "English fallback for '$locale'" (!$usesKorean.Invoke($null, @($locale)))
}
$a = Point 0 0
$b = Point 24 0
$c = Point 0 4
$d = Point 24 4
CheckLayout $parallel 'generated crossover' $true @($a,$b,$c,$d)
CheckLayout $parallel 'crossover in reverse' $true @($d,$c,$b,$a)
CheckLayout $parallel 'straight track between two diagonals' $false @($a,$d,$c,$b)
CheckLayout $parallel 'ordinary branch' $false @($a,$b,$a,$d)
CheckLayout $parallel 'diamond crossing' $false @($a,$b,(Point 12 -10),(Point 12 10))
CheckLayout $parallel 'remote parallel tracks' $false @($a,$b,(Point 0 48),(Point 24 48))
CheckLayout $parallel 'degenerate main' $false @($a,$a,$c,$d)
$ports = @($a,(Point 12 0),(Point 45 5),(Point 57 5),(Point 12 1),(Point 45 4))
CheckLayout $paired 'separate switches with diagonal track' $true $ports
CheckLayout $paired 'separate switches in reverse' $true @($ports[3],$ports[2],$ports[1],$ports[0],$ports[5],$ports[4])
CheckLayout $paired 'ordinary straight track between switches' $false @($a,(Point 12 0),(Point 45 0),(Point 57 0),(Point 12 0),(Point 45 0))
CheckLayout $paired 'siding entering/leaving on the same side' $false @($a,(Point 12 0),(Point 45 5),(Point 57 5),(Point 12 1),(Point 45 6))
CheckLayout $paired 'branch onto another heading' $false @($a,(Point 12 0),(Point 45 5),(Point 57 15),(Point 12 1),(Point 45 4))
$origin = Vertex 0 0 0
$left = [Colossal.Mathematics.Bezier4x3]::new((Vertex -15 0 0),(Vertex -10 0 0),(Vertex -5 0 0),$origin)
$right = [Colossal.Mathematics.Bezier4x3]::new($origin,(Vertex 5 0 0),(Vertex 10 4 0),(Vertex 15 4 0))
$measure = $geometry.GetMethod('Measure')
$grade = $geometry.GetMethod('Grade')
$before = $measure.Invoke($null, @($left, [float]15))
$after = $measure.Invoke($null, @($right, [float]17))
$seam = $grade.Invoke($null, @($before.EndDirection)) + $grade.Invoke($null, @($after.StartDirection))
Check 'smooth endpoint grade through a rising curve' ([math]::Abs($seam) -lt 0.001)
$right.b = Vertex 5 0.3 0
$after = $measure.Invoke($null, @($right, [float]17))
Check 'real six-percent endpoint break' ([math]::Abs($grade.Invoke($null, @($after.StartDirection)) - 6) -lt 0.001)
$right.b = $origin
$after = $measure.Invoke($null, @($right, [float]17))
Check 'repeated control point uses the next derivative' ([math]::Abs($grade.Invoke($null, @($after.StartDirection)) - 40) -lt 0.001)
$model = [Game.Prefabs.TrainData]::new()
$model.m_MaxSpeed = 40
$model.m_Turning = Point 0.4 0
$nativeCap = [Game.Vehicles.VehicleUtils]::GetMaxDriveSpeed($model, [float]30, [float]0.05)
$correctedCap = [Game.Vehicles.VehicleUtils]::GetMaxDriveSpeed($model, [float]30, [float]0)
Check 'game speed formula removes the bend penalty and respects track limit' ($nativeCap -lt $correctedCap -and $correctedCap -eq 30)
$target = $system.GetMethod('CrossoverTarget', [Reflection.BindingFlags]'Static, NonPublic')
$native = [float]0.015
$through = [float]0.003
$external = [float]0.01
$disabled = [float]::PositiveInfinity
Check 'new crossover follows the through track' ($target.Invoke($null, @($native,$native,$through,$false)) -eq $through)
Check 'disabling an owned crossover restores its native curve' ($target.Invoke($null, @($through,$native,$disabled,$true)) -eq $native)
Check 'external bend survives a restoration attempt' ([float]::IsNaN($target.Invoke($null, @($external,$native,$disabled,$false))))
Check 'missing curve defers owned restoration' ([float]::IsNaN($target.Invoke($null, @($through,[float]::NaN,$disabled,$true))))
Check 'negative native bend defers restoration' ([float]::IsNaN($target.Invoke($null, @($through,[float]-1,$disabled,$true))))
$slowModel = $model
$slowModel.m_MaxSpeed = 12
Check 'game speed formula respects vehicle maximum' ([Game.Vehicles.VehicleUtils]::GetMaxDriveSpeed($slowModel, [float]30, [float]0) -eq 12)

$privateStatic = [Reflection.BindingFlags]'Static, NonPublic'
$filter = $system.GetMethod('CrossoverMapRails', $privateStatic)
foreach ($entry in @{'tram'=2; 'train'=1; 'subway'=4; 'all'=7; ''=0; 'invalid'=0}.GetEnumerator()) {
    Check "crossover map filter '$($entry.Key)'" ([int]$filter.Invoke($null, @($entry.Key)) -eq $entry.Value)
}
$step = $system.GetMethod('CrossoverStep', $privateStatic)
Check 'map navigation wraps forward' ($step.Invoke($null, @(2,1,3)) -eq 0)
Check 'map navigation wraps backward' ($step.Invoke($null, @(0,-1,3)) -eq 2)
Check 'one mapped lane stays selected' ($step.Invoke($null, @(0,-1,1)) -eq 0)
Check 'empty map has no destination' ($step.Invoke($null, @(0,1,0)) -eq -1)
$inView = $system.GetMethod('CurveMayBeOnScreen', $privateStatic)
$clip = [UnityEngine.Matrix4x4]::identity
$wide = [Colossal.Mathematics.Bezier4x3]::new((Vertex -2 0 0),(Vertex -1 0 0),(Vertex 1 0 0),(Vertex 2 0 0))
Check 'lane crossing viewport with both ends offscreen' ($inView.Invoke($null, @($clip,$wide)))
$wide.a = Vertex 2 0 0
$wide.b = Vertex 3 0 0
$wide.c = Vertex 4 0 0
Check 'lane entirely outside viewport is culled' (!$inView.Invoke($null, @($clip,$wide)))
$wide.b = Vertex 0 0 0
Check 'curve that can bend into viewport is retained' ($inView.Invoke($null, @($clip,$wide)))
Check 'saved system retains assembly identity' ($system.Assembly.GetName().Version.ToString() -eq '1.7.0.0')

$trackAlignment = $system.GetMethod('ParallelTrackCurves', $privateStatic)
$sameChainage = $system.GetMethod('SameTrackChainage', $privateStatic)
$nearbyTracks = $system.GetMethod('NearbyTrackPositions', $privateStatic)
function StraightTrack([float]$y, [float]$z) {
    [Colossal.Mathematics.Bezier4x3]::new((Vertex 0 $y $z),(Vertex 20 $y $z),(Vertex 40 $y $z),(Vertex 60 $y $z))
}
$first = StraightTrack 10 -2
$second = StraightTrack 10 2
$reverse = [Colossal.Mathematics.Bezier4x3]::new($second.d,$second.c,$second.b,$second.a)
$crossing = [Colossal.Mathematics.Bezier4x3]::new((Vertex 0 10 2),(Vertex 20 10 1),(Vertex 40 10 -1),(Vertex 60 10 -6))
Check 'parallel travel lanes match in either direction' ($trackAlignment.Invoke($null, @($first,$second)) -and $trackAlignment.Invoke($null, @($first,$reverse)))
Check 'crossing curves are not parallel travel lanes' (!$trackAlignment.Invoke($null, @($first,$crossing)))
Check 'stacked tracks are not a double-track pair' (!$trackAlignment.Invoke($null, @($first,(StraightTrack 18 2))))
Check 'duplicated paths with no lateral separation are not a pair' (!$trackAlignment.Invoke($null, @($first,$first)))
$center = StraightTrack 10 0
Check 'same defect on opposite running lanes' ($sameChainage.Invoke($null, @($center,(Vertex 24 10 -2),(Vertex 24 10 2))))
Check 'same defect with offset peak samples' ($sameChainage.Invoke($null, @($center,(Vertex 24 10 -2),(Vertex 28 10 2))))
Check 'two defects far apart along the same track' (!$sameChainage.Invoke($null, @($center,(Vertex 24 10 -2),(Vertex 36 10 2))))
Check 'two defects separated by height' (!$nearbyTracks.Invoke($null, @((Vertex 24 10 -2),(Vertex 24 16 2))))

$settingsType = $system.GetNestedType('PerformanceSettings', [Reflection.BindingFlags]'NonPublic')
$valuesType = $system.GetNestedType('VehiclePerformance', [Reflection.BindingFlags]'NonPublic')
$settings = [Activator]::CreateInstance($settingsType, $true)
$settings.acceleration = 8.0
$baseline = [Activator]::CreateInstance($valuesType, @([float]40, [float]6, [float]12))
foreach ($kmh in 200, 220, 350) {
    $settings.speed = $kmh
    $applied = $settings.ApplyTo($baseline)
    Check "vehicle settings match the stored float at $kmh km/h" ($settings.Matches($applied))
}
$settings.speed = 220
$applied = $settings.ApplyTo($baseline)
$bits = [BitConverter]::ToInt32([BitConverter]::GetBytes([float]$applied.speed), 0)
$neighbor = [BitConverter]::ToSingle([BitConverter]::GetBytes([int]($bits + 1)), 0)
$rounded = [Activator]::CreateInstance($valuesType, @($neighbor, [float]8, [float]10))
Check 'speed rounding and unmanaged braking do not trigger a vehicle warning' ($settings.Matches($rounded))
$slower = [Activator]::CreateInstance($valuesType, @([float](219.9 / 3.6), [float]8, [float]12))
Check 'vehicle warning detects a real speed difference' (!$settings.Matches($slower))
$changedAcceleration = [Activator]::CreateInstance($valuesType, @($applied.speed, [float]7.9, [float]12))
Check 'vehicle warning detects changed acceleration' (!$settings.Matches($changedAcceleration))
$settings.braking = 12
Check 'vehicle warning detects changed managed braking' (!$settings.Matches($rounded))
$performanceModelType = $system.GetNestedType('PerformanceModel', [Reflection.BindingFlags]'NonPublic')
$performanceGroupType = $system.GetNestedType('PerformanceGroup', [Reflection.BindingFlags]'NonPublic')
$models = [Array]::CreateInstance($performanceModelType, 0)
$localizedGroup = [Activator]::CreateInstance($performanceGroupType,
    @('tram', '기본 트램', 'Base-game trams', [Game.Net.TrackTypes]::Tram, $models))
$localizedGroup.message = [ValueTuple[string,string]]::new('차량 설정 상태', 'Vehicle settings status')
$localeFlag = $system.GetField('korean', $privateStatic)
try {
    $localeFlag.SetValue($null, $false)
    Check 'stored performance status publishes in English' ($localizedGroup.localizedMessage -eq 'Vehicle settings status')
    $localeFlag.SetValue($null, $true)
    Check 'stored performance status republishes in Korean after locale switch' ($localizedGroup.localizedMessage -eq '차량 설정 상태')
} finally {
    $localeFlag.SetValue($null, $false)
}
$owned = [Activator]::CreateInstance($performanceModelType, @('TramEngine01', 'Tram', 'Tram'))
$owned.original = $baseline
$owned.applied = $settings
$changedBrake = [Activator]::CreateInstance($valuesType, @($applied.speed, [float]8, [float]10))
$restored = $owned.BeforeOverride($changedBrake)
Check 'reset restores owned speed and preserves a changed brake' ($restored.speed -eq $baseline.speed -and $restored.braking -eq $changedBrake.braking)
Check 'reset preserves the adjacent float written by another source' ($owned.BeforeOverride($rounded).speed -eq $rounded.speed)
Check 'reset preserves an externally changed speed' ($owned.BeforeOverride($slower).speed -eq $slower.speed)
[void][Reflection.Assembly]::LoadFrom("$managed\Newtonsoft.Json.dll")
$legacy = [Newtonsoft.Json.JsonConvert]::DeserializeObject('{"speed":220.0,"acceleration":8.0}', $settingsType)
Check 'previously saved settings apply the expected tram speed and retain its brake' ($legacy.Matches($changedBrake) -and $legacy.ApplyTo($baseline).braking -eq $baseline.braking)
