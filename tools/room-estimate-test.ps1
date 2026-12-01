$ErrorActionPreference = 'Stop'
# Offline check of the reverb room estimator (V2PlayerEnvironmentTelemetry.CalculateRoomAcoustics): feeds it synthetic
# ray results for a flat plain under open sky, a closed room, a canyon, and the enclosed-cockpit rule.
$bin = 'C:\Program Files (x86)\Steam\steamapps\common\SpaceEngineers\Bin64'
$dll = Join-Path (Split-Path $PSScriptRoot -Parent) 'bin\Release\net48\Realistic Sound Plus.dll'
Add-Type -TypeDefinition @"
using System; using System.IO; using System.Reflection; using System.Collections.Generic; using System.Text;
public static class RoomEstimateTest {
    public static string Bin; static readonly Dictionary<string, Assembly> Cache = new Dictionary<string, Assembly>();
    public static void Install() { AppDomain.CurrentDomain.AssemblyResolve += (s, e) => {
        string name = new AssemblyName(e.Name).Name; Assembly a;
        if (Cache.TryGetValue(name, out a)) return a;
        Cache[name] = null; string p = Path.Combine(Bin, name + ".dll");
        if (File.Exists(p)) { a = Assembly.LoadFrom(p); Cache[name] = a; }
        return a; }; }
    const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static Assembly _asm; static Type _tel, _acc, _probe, _settingsType, _filter; static MethodInfo _calc, _add; static object _settings;

    // 32 directions spread evenly over the sphere (y = up).
    static IEnumerable<double[]> Directions(int n) { double ga = Math.PI * (3 - Math.Sqrt(5));
        for (int i = 0; i < n; i++) { double y = 1 - 2 * (i + 0.5) / n; double r = Math.Sqrt(1 - y * y); double t = ga * i; yield return new[] { Math.Cos(t) * r, y, Math.Sin(t) * r }; } }

    static string Run(string label, float rayLength, Func<double[], double> hitDistance) {
        object acc = Activator.CreateInstance(_acc, All, null, new object[] { rayLength }, null);
        int hits = 0, rays = 0;
        if (hitDistance != null) foreach (double[] d in Directions(32)) { double dist = hitDistance(d); bool hit = dist > 0 && dist <= rayLength; rays++; if (hit) hits++; _add.Invoke(acc, new object[] { true, hit, (float)(hit ? dist : rayLength) }); }
        object est = _calc.Invoke(null, new object[] { acc, Activator.CreateInstance(_probe), rayLength, _settings });
        Type t = est.GetType(); Func<string, object> f = n => t.GetField(n, All).GetValue(est);
        if (!(bool)f("Available")) return string.Format("{0,-34} hits {1,2}/{2,2}  -> no usable estimate (falls back to the manual reverb settings)", label, hits, rays);
        return string.Format("{0,-34} hits {1,2}/{2,2}  src={3,-8} radius={4,6:0.0} m  decay={5,5:0.00} s  tail={6,6:0.0} dB  early={7,5:0.0} dB  closed={8:0.00}  roomSize={9:0.00}  predelay={10:0} ms",
            label, hits, rays, f("Source"), f("EquivalentRadius"), f("DecaySeconds"), f("TailGainDb"), f("EarlyGainDb"), f("ClosedFraction"), f("RoomSize"), f("PredelayMs"));
    }

    static void SetCabin(bool on) {
        _filter.GetField("_cockpitProbeUtc", All).SetValue(null, on ? DateTime.UtcNow.AddHours(1) : DateTime.MinValue);   // freeze / release the in-game probe
        _filter.GetField("_cockpitEnclosed", All).SetValue(null, on);
        _filter.GetField("_cockpitCabin", All).SetValue(null, on ? 1f : 0f);
        _filter.GetField("_cockpitCabinUtc", All).SetValue(null, DateTime.UtcNow);
    }
    static void SetCabinBox(float x, float y, float z) {   // same maths as the in-game probe, block box in metres
        float k = 0.7f; x *= k; y *= k; z *= k;
        float r = Math.Max(0.6f, Math.Min(4f, (float)Math.Pow(3.0 * x * y * z / (4.0 * Math.PI), 1.0 / 3.0)));
        float near = Math.Max(0.35f, Math.Min(3f, Math.Min(x, Math.Min(y, z)) * 0.5f)); float far = Math.Max(near, Math.Min(6f, Math.Max(x, Math.Max(y, z)) * 0.5f));
        _filter.GetField("_cockpitCabinRadius", All).SetValue(null, r); _filter.GetField("_cockpitCabinNear", All).SetValue(null, near); _filter.GetField("_cockpitCabinFar", All).SetValue(null, far);
    }

    public static string Go(string pluginDll) {
        var sb = new StringBuilder();
        _asm = Assembly.Load(File.ReadAllBytes(pluginDll));
        _tel = _asm.GetType("RealisticSoundPlus.AudioEngineV2.V2PlayerEnvironmentTelemetry");
        _filter = _asm.GetType("RealisticSoundPlus.AudioEngineV2.V2PlayerFilterRuntime");
        _acc = _tel.GetNestedType("RoomRayAccumulator", All); _probe = _tel.GetNestedType("OxygenProbe", All);
        _calc = _tel.GetMethod("CalculateRoomAcoustics", All); _add = _acc.GetMethod("Add", All);
        _settingsType = _asm.GetType("RealisticSoundPlus.RealisticSoundPlusSettings"); _settings = Activator.CreateInstance(_settingsType);
        const float ray = 188f; const double h = 1.7;
        SetCabin(false);
        sb.AppendLine(Run("flat plain, open sky (eye 1.7 m)", ray, d => d[1] < 0 ? h / -d[1] : -1));
        sb.AppendLine(Run("hilltop (ground falls away)", ray, d => d[1] < -0.55 ? h / -d[1] : -1));
        sb.AppendLine(Run("closed room, walls ~5 m", ray, d => 5.0));
        sb.AppendLine(Run("closed hall, walls ~30 m", ray, d => 30.0));
        sb.AppendLine(Run("canyon: floor + 2 walls 12 m, open top/ends", ray, d => d[1] < -0.2 ? h / -d[1] : (Math.Abs(d[0]) > 0.5 ? 12.0 / Math.Abs(d[0]) : -1)));
        sb.AppendLine(Run("open space, nothing in range", ray, d => -1));
        SetCabin(true); SetCabinBox(1.5f, 2.0f, 3.0f);
        sb.AppendLine(Run("COCKPIT small-grid (1.5x2x3 m box), rays as at Mark 2", ray, d => d[1] < 0.4 ? 8.9 : -1));
        SetCabin(true); SetCabinBox(1.5f, 2.0f, 3.0f);
        sb.AppendLine(Run("COCKPIT small-grid, deep space (no hits)", ray, d => -1));
        SetCabin(true); SetCabinBox(2.5f, 2.5f, 2.5f);
        sb.AppendLine(Run("COCKPIT large-grid (2.5 m cube)", ray, d => -1));
        SetCabin(false);
        return sb.ToString();
    }
}
"@
[RoomEstimateTest]::Bin = $bin
[RoomEstimateTest]::Install()
$vrage = [Reflection.Assembly]::LoadFrom("$bin\VRage.dll")
$mylog = $vrage.GetType('VRage.Utils.MyLog'); $flags = [Reflection.BindingFlags]'Instance,Static,Public,NonPublic'
$defProp = $mylog.GetProperty('Default', $flags)
if ($null -eq $defProp.GetValue($null)) { $ctor = $mylog.GetConstructors([Reflection.BindingFlags]'Instance,Public,NonPublic') | Sort-Object { $_.GetParameters().Count } | Select-Object -First 1; $defProp.SetValue($null, $ctor.Invoke(@($false)), $null) }
[RoomEstimateTest]::Go($dll)
