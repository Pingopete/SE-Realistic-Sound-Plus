$ErrorActionPreference = 'Stop'
$bin = 'C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64'
$built = 'D:\Projects\Space Engineers Stuff\Plugins\Realistic Sound Plus\bin\Release\net48\Realistic Sound Plus.dll'
$scratch = Split-Path -Parent $MyInvocation.MyCommand.Path
# Emulate the loader: it loads its own copy of the plugin from a file (LoadFrom). Use a scratch copy so the build
# output is never locked by this test.
$pluginCopy = Join-Path $scratch 'plugin-under-test.dll'
Copy-Item $built $pluginCopy -Force

Add-Type -TypeDefinition @"
using System; using System.IO; using System.Reflection; using System.Collections.Generic;
public static class RspTestResolver2 {
    public static string Bin; static readonly Dictionary<string, Assembly> Cache = new Dictionary<string, Assembly>();
    public static void Install() { AppDomain.CurrentDomain.AssemblyResolve += (s, e) => {
        string name = new AssemblyName(e.Name).Name; Assembly a;
        if (Cache.TryGetValue(name, out a)) return a;
        Cache[name] = null;
        string p = Path.Combine(Bin, name + ".dll");
        if (File.Exists(p)) { a = Assembly.LoadFrom(p); Cache[name] = a; }
        return a; }; }
}
"@
[RspTestResolver2]::Bin = $bin
[RspTestResolver2]::Install()
$all = [Reflection.BindingFlags]'Instance,Static,Public,NonPublic'

function Get-RspPatches {
    $harmony = [AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq '0Harmony' } | Select-Object -First 1
    $ht = $harmony.GetType('HarmonyLib.Harmony')
    $methods = @($ht.GetMethod('GetAllPatchedMethods').Invoke($null, @()))
    $rows = @()
    foreach ($m in $methods) {
        $info = $ht.GetMethod('GetPatchInfo').Invoke($null, @($m))
        if (-not $info) { continue }
        foreach ($kind in 'Prefixes', 'Postfixes', 'Transpilers', 'Finalizers') {
            foreach ($p in @($info.$kind)) {
                if ($p.owner -eq 'pete.realistic-sound-plus') {
                    $rows += [pscustomobject]@{ Target = "$($m.DeclaringType.Name).$($m.Name)"; Kind = $kind; PatchAssembly = $p.PatchMethod.DeclaringType.Assembly; PatchType = $p.PatchMethod.DeclaringType.Name }
                }
            }
        }
    }
    return $rows
}

"=== 1. loader loads plugin.dll and finds exactly one IPlugin"
$pluginAsm = [Reflection.Assembly]::LoadFrom($pluginCopy)
$iplugin = ([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq 'VRage' } | Select-Object -First 1)
if (-not $iplugin) { $iplugin = [Reflection.Assembly]::LoadFrom("$bin\VRage.dll") }
$ipluginType = $iplugin.GetType('VRage.Plugins.IPlugin')
$impls = @($pluginAsm.GetTypes() | Where-Object { $ipluginType.IsAssignableFrom($_) -and -not $_.IsAbstract })
"IPlugin implementations: " + (($impls | ForEach-Object FullName) -join ', ')

# The game creates MyLog.Default at startup; a bare test process has none, so give it one (it writes nowhere).
$mylog = $iplugin.GetType('VRage.Utils.MyLog')
$defProp = $mylog.GetProperty('Default', $all)
if ($null -eq $defProp.GetValue($null)) {
    $ctor = $mylog.GetConstructors([Reflection.BindingFlags]'Instance,Public,NonPublic') | Sort-Object { $_.GetParameters().Count } | Select-Object -First 1
    $ctorArgs = @($ctor.GetParameters() | ForEach-Object { if ($_.ParameterType -eq [bool]) { $false } else { $null } })
    $defProp.SetValue($null, $ctor.Invoke($ctorArgs), $null)
    "test setup: created MyLog.Default (ctor args: $($ctorArgs.Count))"
}

"=== 2. bootstrap Init -> logic started from the byte-loaded copy"
$bt = $pluginAsm.GetType('RealisticSoundPlus.BootstrapPlugin')
"logic path: " + $bt.GetField('LogicPath').GetValue($null)
$boot = [Activator]::CreateInstance($bt)
$boot.Init($null)
$core1 = $bt.GetField('_core', $all).GetValue($boot)
$asm1 = $bt.GetField('_coreAssembly', $all).GetValue($boot)
if (-not $core1) { throw "core did not start" }
"core started: $($core1.GetType().FullName)  generation=$($bt.GetField('_generation', $all).GetValue($boot))"
"core assembly is a separate copy from plugin.dll: " + (-not [object]::ReferenceEquals($asm1, $pluginAsm)) + "  (location empty = byte-loaded: '" + $asm1.Location + "')"
$pt1 = $asm1.GetType('RealisticSoundPlus.Plugin')
"HostedByBootstrap=$($pt1.GetProperty('HostedByBootstrap').GetValue($null))  BuildStamp=$($pt1.GetProperty('BuildStamp').GetValue($null))  LoadGeneration=$($pt1.GetProperty('LoadGeneration').GetValue($null))"
$sm = $asm1.GetType('RealisticSoundPlus.SettingsManager')
$cur = $sm.GetProperty('Current', $all).GetValue($null)
"settings deserialized in the byte-loaded copy (XmlSerializer): EngineGain=$($cur.EngineGain) V2DebugLogEnabled=$($cur.V2DebugLogEnabled) PlayerEnvWindowPanelBoost=$($cur.PlayerEnvWindowPanelBoost)"

$p1 = @(Get-RspPatches)
"patches applied by load #1: $($p1.Count)"
$p1 | Group-Object Target | Sort-Object Name | ForEach-Object { "   " + $_.Name + "  [" + (($_.Group | ForEach-Object { $_.Kind.Substring(0, 3) + ':' + $_.PatchType }) -join ', ') + "]" }
function Count-In($rows, $asm) { @($rows | Where-Object { [object]::ReferenceEquals($_.PatchAssembly, $asm) }).Count }
"patch methods by owning copy: byte-loaded#1=$(Count-In $p1 $asm1) plugin.dll=$(Count-In $p1 $pluginAsm) total=$($p1.Count)"
"sound-ledger hooks present: PlaySound=" + (@($p1 | Where-Object { $_.Target -eq 'MyXAudio2.PlaySound' }).Count) + " GetSound=" + (@($p1 | Where-Object { $_.Target -eq 'MyXAudio2.GetSound' }).Count)

"=== 3. hot reload (request flag -> bootstrap.Update)"
$pt1.GetMethod('RequestHotReload').Invoke($null, @())
$boot.Update()
$core2 = $bt.GetField('_core', $all).GetValue($boot)
$asm2 = $bt.GetField('_coreAssembly', $all).GetValue($boot)
if (-not $core2) { throw "core missing after reload" }
"new core instance: " + (-not [object]::ReferenceEquals($core1, $core2)) + "   new assembly copy: " + (-not [object]::ReferenceEquals($asm1, $asm2)) + "   generation=$($bt.GetField('_generation', $all).GetValue($boot))"
$pt2 = $asm2.GetType('RealisticSoundPlus.Plugin')
"new copy: HostedByBootstrap=$($pt2.GetProperty('HostedByBootstrap').GetValue($null)) LoadGeneration=$($pt2.GetProperty('LoadGeneration').GetValue($null))"
$p2 = @(Get-RspPatches)
"patches after reload: $($p2.Count)  (was $($p1.Count))"
"patch methods by owning copy after reload: old#1=$(Count-In $p2 $asm1) new#2=$(Count-In $p2 $asm2) plugin.dll=$(Count-In $p2 $pluginAsm) total=$($p2.Count)"
"old copy's reload flag consumed: " + (-not $pt1.GetMethod('ConsumeHotReloadRequest').Invoke($null, @()))

"module ids: plugin.dll=$($pluginAsm.ManifestModule.ModuleVersionId)  copy#1=$($asm1.ManifestModule.ModuleVersionId)  copy#2=$($asm2.ManifestModule.ModuleVersionId)"
"=== 3b. hang recorder: stall the 'game thread' for 12 s after the reload and expect a report"
$testStart = Get-Date
Start-Sleep -Seconds 12
$report = Get-ChildItem "$env:APPDATA\SpaceEngineers\RealisticSoundPlus" -Filter 'hotreload-hang-*.txt' | Where-Object { $_.LastWriteTime -ge $testStart.AddSeconds(-2) } | Sort-Object LastWriteTime | Select-Object -Last 1
if ($report) { "report written: $($report.Name) ($($report.Length) bytes)"; Get-Content $report.FullName | Select-Object -First 16 | ForEach-Object { "   | " + $_ }; Remove-Item $report.FullName -Force; "(test report deleted)" } else { "NO REPORT WRITTEN" }
"=== 4. second reload, then dispose"
$pt2.GetMethod('RequestHotReload').Invoke($null, @())
$boot.Update()
"generation=$($bt.GetField('_generation', $all).GetValue($boot))  patches=$(@(Get-RspPatches).Count)"
$boot.Dispose()
"patches after Dispose: $(@(Get-RspPatches).Count)"
"copies of the plugin assembly now loaded in this process: " + @([AppDomain]::CurrentDomain.GetAssemblies() | Where-Object { $_.GetName().Name -eq 'Realistic Sound Plus' }).Count
