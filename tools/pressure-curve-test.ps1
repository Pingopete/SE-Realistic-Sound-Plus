$ErrorActionPreference = 'Stop'
# Offline check of the shared pressure stage (V2AirPressure) and the upstream rate limit
# (V2PlayerEnvironmentTelemetry.ResolveLocalAtmosphere): prints the level / tone curve, the combined result with a
# wall in the way, and how an instant vacuum->air step and a slow ramp come out of the limiter.
$bin = 'C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64'
$dll = Join-Path (Split-Path $PSScriptRoot -Parent) 'bin\Release\net48\Realistic Sound Plus.dll'
Add-Type -TypeDefinition @"
using System; using System.IO; using System.Reflection; using System.Collections.Generic; using System.Text; using System.Threading;
public static class PressureCurveTest {
    public static string Bin; static readonly Dictionary<string, Assembly> Cache = new Dictionary<string, Assembly>();
    public static void Install() { AppDomain.CurrentDomain.AssemblyResolve += (s, e) => {
        string name = new AssemblyName(e.Name).Name; Assembly a;
        if (Cache.TryGetValue(name, out a)) return a;
        Cache[name] = null; string p = Path.Combine(Bin, name + ".dll");
        if (File.Exists(p)) { a = Assembly.LoadFrom(p); Cache[name] = a; }
        return a; }; }
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    public static string Go(string pluginDll) {
        var sb = new StringBuilder();
        Assembly asm = Assembly.Load(File.ReadAllBytes(pluginDll));
        Type air = asm.GetType("RealisticSoundPlus.AudioEngineV2.V2AirPressure");
        Type tel = asm.GetType("RealisticSoundPlus.AudioEngineV2.V2PlayerEnvironmentTelemetry");
        Type st = asm.GetType("RealisticSoundPlus.RealisticSoundPlusSettings");
        object settings = Activator.CreateInstance(st);
        asm.GetType("RealisticSoundPlus.SettingsManager").GetProperty("Current", All).SetValue(null, settings, null);
        MethodInfo level = air.GetMethod("Level", All), tone = air.GetMethod("ToneCutoff", All), series = air.GetMethod("SeriesCutoff", All);
        Func<float, float> L = p => (float)level.Invoke(null, new object[] { p, settings });
        Func<float, float> T = p => (float)tone.Invoke(null, new object[] { p, 8000f, settings });
        Func<float, string> dB = g => g <= 0 ? " -inf" : (20 * Math.Log10(g)).ToString("0.0").PadLeft(5);
        sb.AppendLine("defaults: level curve " + st.GetProperty("PressureLevelCurve").GetValue(settings, null) + ", tone floor " + st.GetProperty("PressureToneFloor").GetValue(settings, null) + " Hz, change time " + st.GetProperty("PressureChangeSeconds").GetValue(settings, null) + " s");
        sb.AppendLine("pressure | level dB | tone Hz | with a wall that alone gives 500 Hz: combined Hz");
        foreach (float p in new[] { 0f, 0.05f, 0.1f, 0.25f, 0.4f, 0.5f, 0.6f, 0.75f, 0.9f, 1f })
            sb.AppendLine(string.Format("  {0,4:0.00}   |  {1}   | {2,6:0}  | {3,6:0}", p, dB(L(p)), T(p), (float)series.Invoke(null, new object[] { 500f, T(p), 8000f })));
        sb.AppendLine("series check: clear+clear = " + ((float)series.Invoke(null, new object[] { 8000f, 8000f, 8000f })).ToString("0") + " Hz, 500+clear = " + ((float)series.Invoke(null, new object[] { 500f, 8000f, 8000f })).ToString("0") + " Hz");

        // Rate limit: drive the listener-pressure resolver with an outside-air reading (no room), 20 Hz.
        MethodInfo resolve = tel.GetMethod("ResolveLocalAtmosphere", All);
        ParameterInfo[] ps = resolve.GetParameters();
        object probe = Activator.CreateInstance(ps[1].ParameterType), listener = Activator.CreateInstance(ps[2].ParameterType);
        Func<float, float> R = ext => (float)resolve.Invoke(null, new object[] { ext, probe, listener });
        R(0f); Thread.Sleep(60); R(0f);
        sb.AppendLine("instant step 0 -> 1 (an airlock filling in one tick), output every 250 ms:");
        var t0 = DateTime.UtcNow; var line = new StringBuilder("  "); int next = 0;
        while ((DateTime.UtcNow - t0).TotalSeconds < 2.1) { float v = R(1f); double t = (DateTime.UtcNow - t0).TotalSeconds; if (t * 1000 >= next) { line.Append(string.Format("{0:0.00}s={1:0.00}  ", t, v)); next += 250; } Thread.Sleep(50); }
        sb.AppendLine(line.ToString());
        sb.AppendLine("slow ramp 1 -> 0 at 0.13/s (a hangar venting), reading vs output every 500 ms:");
        t0 = DateTime.UtcNow; line = new StringBuilder("  "); next = 0;
        while ((DateTime.UtcNow - t0).TotalSeconds < 3.1) { double t = (DateTime.UtcNow - t0).TotalSeconds; float raw = (float)Math.Max(0, 1 - 0.13 * t); float v = R(raw); if (t * 1000 >= next) { line.Append(string.Format("{0:0.0}s {1:0.00}->{2:0.00}  ", t, raw, v)); next += 500; } Thread.Sleep(50); }
        sb.AppendLine(line.ToString());
        return sb.ToString();
    }
}
"@
[PressureCurveTest]::Bin = $bin
[PressureCurveTest]::Install()
$vrage = [Reflection.Assembly]::LoadFrom("$bin\VRage.dll")
$mylog = $vrage.GetType('VRage.Utils.MyLog'); $flags = [Reflection.BindingFlags]'Instance,Static,Public,NonPublic'
$defProp = $mylog.GetProperty('Default', $flags)
if ($null -eq $defProp.GetValue($null)) { $ctor = $mylog.GetConstructors([Reflection.BindingFlags]'Instance,Public,NonPublic') | Sort-Object { $_.GetParameters().Count } | Select-Object -First 1; $defProp.SetValue($null, $ctor.Invoke(@($false)), $null) }
[PressureCurveTest]::Go($dll)
