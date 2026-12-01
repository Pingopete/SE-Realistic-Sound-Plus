param([float]$HullWeight = 0.737, [float]$HullHz = 101.35, [float]$ContactWeight = 0.25, [float]$ContactHz = 80, [float]$Range = 30.2)
$ErrorActionPreference = 'Stop'
# Offline check of how a block sound's three paths (direct air, hull -> surrounding air, hull -> body) combine at
# different pressures, using the plugin's own combine functions. Listener standing on the ship, helmet open.
$bin = 'C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64'
$dll = Join-Path (Split-Path $PSScriptRoot -Parent) 'bin\Release\net48\Realistic Sound Plus.dll'
Add-Type -TypeDefinition @"
using System; using System.IO; using System.Reflection; using System.Collections.Generic; using System.Text;
public static class BlockPathsTest {
    public static string Bin; static readonly Dictionary<string, Assembly> Cache = new Dictionary<string, Assembly>();
    public static void Install() { AppDomain.CurrentDomain.AssemblyResolve += (s, e) => {
        string name = new AssemblyName(e.Name).Name; Assembly a;
        if (Cache.TryGetValue(name, out a)) return a;
        Cache[name] = null; string p = Path.Combine(Bin, name + ".dll");
        if (File.Exists(p)) { a = Assembly.LoadFrom(p); Cache[name] = a; }
        return a; }; }
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    public static string Go(string pluginDll, float hullW, float hullHz, float contactW, float contactHz, float range) {
        var sb = new StringBuilder();
        Assembly asm = Assembly.Load(File.ReadAllBytes(pluginDll));
        Type air = asm.GetType("RealisticSoundPlus.AudioEngineV2.V2AirPressure");
        Type rt = asm.GetType("RealisticSoundPlus.AudioEngineV2.V2PlayerFilterRuntime");
        Type st = asm.GetType("RealisticSoundPlus.RealisticSoundPlusSettings");
        object settings = Activator.CreateInstance(st);
        MethodInfo level = air.GetMethod("Level", All), tone = air.GetMethod("ToneCutoff", All), series = air.GetMethod("SeriesCutoff", All);
        MethodInfo combine = rt.GetMethod("CombinePath", All), blend = rt.GetMethod("BlendCutoff", All), mvg = rt.GetMethod("CalculateMuffleVolumeGain", All);
        float clear = 8000f, wallFloor = 5f, wallWeight = 2.5f;
        Func<float, string> dB = g => g <= 0.00001f ? " -inf" : (20 * Math.Log10(g)).ToString("0.0").PadLeft(5);
        Action<string, float, float> run = (label, distance, wall) => {
            sb.AppendLine(label + string.Format("  (distance {0} m, wall muffle {1:0.00})", distance, wall));
            sb.AppendLine("   pressure | direct air  | hull->air   | contact     || heard: level, cutoff");
            float reach = (float)Math.Pow(Math.Max(0, 1 - distance / range), 1.5);
            foreach (float p in new[] { 1f, 0.75f, 0.5f, 0.25f, 0.1f, 0f }) {
                float lvl = (float)level.Invoke(null, new object[] { p, settings });
                float airGain = (float)mvg.Invoke(null, new object[] { wall, wallWeight }) * lvl * (1f - wall);   // est. gain (1-wall) x muffle volume gain x pressure level
                float airHz = (float)series.Invoke(null, new object[] { (float)blend.Invoke(null, new object[] { clear, wallFloor, wall }), (float)tone.Invoke(null, new object[] { p, clear, settings }), clear });
                float hullAir = hullW * lvl * reach, contact = contactW * reach;
                object[] a = { airGain, airHz, hullAir, hullHz }; combine.Invoke(null, a);
                object[] b = { a[0], a[1], contact, contactHz }; combine.Invoke(null, b);
                sb.AppendLine(string.Format("     {0,4:0.00}   | {1} dB {2,5:0} | {3} dB {4,4:0} | {5} dB {6,3:0} || {7} dB, {8,5:0} Hz", p, dB(airGain), airHz, dB(hullAir), hullHz, dB(contact), contactHz, dB((float)b[0]), (float)b[1]));
            }
        };
        run("MACHINE BEHIND A WALL", 8f, 0.98f);
        run("MACHINE IN THE SAME ROOM, close", 0.6f, 0f);
        run("MACHINE THROUGH A THIN WALL / DOORWAY", 12f, 0.4f);
        return sb.ToString();
    }
}
"@
[BlockPathsTest]::Bin = $bin
[BlockPathsTest]::Install()
$vrage = [Reflection.Assembly]::LoadFrom("$bin\VRage.dll")
$mylog = $vrage.GetType('VRage.Utils.MyLog'); $flags = [Reflection.BindingFlags]'Instance,Static,Public,NonPublic'
$defProp = $mylog.GetProperty('Default', $flags)
if ($null -eq $defProp.GetValue($null)) { $ctor = $mylog.GetConstructors([Reflection.BindingFlags]'Instance,Public,NonPublic') | Sort-Object { $_.GetParameters().Count } | Select-Object -First 1; $defProp.SetValue($null, $ctor.Invoke(@($false)), $null) }
[BlockPathsTest]::Go($dll, $HullWeight, $HullHz, $ContactWeight, $ContactHz, $Range)
