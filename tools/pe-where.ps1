param([string]$Dll = 'C:\Windows\System32\xaudio2_9.dll')
# Works out WHICH function of a system DLL a set of "export+offset" stack frames belongs to, with no symbols:
# exports + the x64 function table (.pdata) give exact function ranges; a byte scan for direct calls gives a
# call graph; a scan of read-only data for function pointers gives COM vtable slots.
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @"
using System; using System.Collections.Generic; using System.IO; using System.Linq; using System.Text;
public static class PeWhere {
    static byte[] B; static ulong ImageBase; struct Sec { public string Name; public uint VA, VSize, Raw, RawSize; }
    static List<Sec> Secs = new List<Sec>(); static uint[] FBegin, FEnd; public static SortedDictionary<uint, string> Exports = new SortedDictionary<uint, string>();
    static int Off(uint rva) { foreach (var s in Secs) if (rva >= s.VA && rva < s.VA + Math.Max(s.VSize, s.RawSize)) return (int)(rva - s.VA + s.Raw); return -1; }
    static uint U32(int o) { return BitConverter.ToUInt32(B, o); } static ushort U16(int o) { return BitConverter.ToUInt16(B, o); }
    static string Str(int o) { int e = o; while (B[e] != 0) e++; return Encoding.ASCII.GetString(B, o, e - o); }
    public static void Load(string path) {
        B = File.ReadAllBytes(path); int pe = (int)U32(0x3C); int opt = pe + 24; int nsec = U16(pe + 6); int optSize = U16(pe + 20);
        ImageBase = BitConverter.ToUInt64(B, opt + 24);
        int sec = opt + optSize;
        for (int i = 0; i < nsec; i++) { int o = sec + i * 40; Secs.Add(new Sec { Name = Encoding.ASCII.GetString(B, o, 8).TrimEnd('\0'), VSize = U32(o + 8), VA = U32(o + 12), RawSize = U32(o + 16), Raw = U32(o + 20) }); }
        uint expRva = U32(opt + 112), pdataRva = U32(opt + 112 + 3 * 8), pdataSize = U32(opt + 112 + 3 * 8 + 4);
        int e = Off(expRva); uint nFuncs = U32(e + 20), nNames = U32(e + 24); int funcs = Off(U32(e + 28)), names = Off(U32(e + 32)), ords = Off(U32(e + 36));
        for (int i = 0; i < nNames; i++) { string n = Str(Off(U32(names + i * 4))); uint rva = U32(funcs + U16(ords + i * 2) * 4); Exports[rva] = n; }
        int p = Off(pdataRva); int cnt = (int)(pdataSize / 12); FBegin = new uint[cnt]; FEnd = new uint[cnt];
        for (int i = 0; i < cnt; i++) { FBegin[i] = U32(p + i * 12); FEnd[i] = U32(p + i * 12 + 4); }
    }
    static int Func(uint rva) { int lo = 0, hi = FBegin.Length - 1; while (lo <= hi) { int mid = (lo + hi) / 2; if (rva < FBegin[mid]) hi = mid - 1; else if (rva >= FEnd[mid]) lo = mid + 1; else return mid; } return -1; }
    static bool IsFuncStart(uint rva) { int i = Array.BinarySearch(FBegin, rva); return i >= 0; }
    public static string Name(uint rva) { uint best = 0; string n = null; foreach (var kv in Exports) { if (kv.Key <= rva) { best = kv.Key; n = kv.Value; } else break; } return n == null ? "?" : n + "+0x" + (rva - best).ToString("X"); }
    public static uint Rva(string export, uint offset) { foreach (var kv in Exports) if (kv.Value == export) return kv.Key + offset; throw new Exception("no export " + export); }
    // Direct call / jump targets inside one function (heuristic byte scan, accepted only when the target is a real function start).
    static List<uint> Calls(int f) { var r = new List<uint>(); int o = Off(FBegin[f]); int len = (int)(FEnd[f] - FBegin[f]);
        for (int i = 0; i + 5 <= len; i++) { byte op = B[o + i]; if (op != 0xE8 && op != 0xE9) continue; uint t = (uint)(FBegin[f] + i + 5 + BitConverter.ToInt32(B, o + i + 1)); if (IsFuncStart(t) && !r.Contains(t)) r.Add(t); }
        return r; }
    // A logical function can be split into several .pdata fragments; treat a fragment's jumps as part of the walk.
    public static Dictionary<uint, int> Reach(uint startRva, int maxDepth) { var seen = new Dictionary<uint, int>(); var q = new Queue<uint>(); int f0 = Func(startRva); if (f0 < 0) return seen; seen[FBegin[f0]] = 0; q.Enqueue(FBegin[f0]);
        while (q.Count > 0) { uint cur = q.Dequeue(); int d = seen[cur]; if (d >= maxDepth) continue; foreach (uint t in Calls(Func(cur))) if (!seen.ContainsKey(t)) { seen[t] = d + 1; q.Enqueue(t); } }
        return seen; }
    public static string Describe(uint rva) { int f = Func(rva); if (f < 0) return "rva 0x" + rva.ToString("X") + " not in a function"; return "rva 0x" + rva.ToString("X") + "  function [0x" + FBegin[f].ToString("X") + "..0x" + FEnd[f].ToString("X") + ") size " + (FEnd[f] - FBegin[f]) + "  offset-in-function 0x" + (rva - FBegin[f]).ToString("X"); }
    public static uint FuncStart(uint rva) { int f = Func(rva); return f < 0 ? 0 : FBegin[f]; }
    // Where is this function's address stored as data (vtable slots)?
    public static string Vtables(uint funcRva) { var sb = new StringBuilder(); ulong want = ImageBase + funcRva;
        foreach (var s in Secs) { if (s.Name == ".text") continue; for (int o = (int)s.Raw; o + 8 <= s.Raw + s.RawSize; o += 8) { if (BitConverter.ToUInt64(B, o) != want) continue;
            int start = o; while (start - 8 >= s.Raw) { ulong v = BitConverter.ToUInt64(B, start - 8); if (v < ImageBase || !IsFuncStart((uint)(v - ImageBase))) break; start -= 8; }
            int end = o; while (end + 8 < s.Raw + s.RawSize) { ulong v = BitConverter.ToUInt64(B, end + 8); if (v < ImageBase || !IsFuncStart((uint)(v - ImageBase))) break; end += 8; }
            sb.AppendLine("    stored in " + s.Name + " table at rva 0x" + (start - s.Raw + s.VA).ToString("X") + "  slot " + ((o - start) / 8) + " of " + ((end - start) / 8 + 1)); } }
        return sb.Length == 0 ? "    (not stored in any data table)\r\n" : sb.ToString(); }
    public static string Callers(uint funcStart) { var r = new List<string>(); for (int f = 0; f < FBegin.Length; f++) if (Calls(f).Contains(funcStart)) r.Add("0x" + FBegin[f].ToString("X")); return string.Join(", ", r.Take(12)) + (r.Count > 12 ? " ...(" + r.Count + ")" : ""); }
}
"@
[PeWhere]::Load($Dll)
"exports by address:"; foreach ($kv in [PeWhere]::Exports.GetEnumerator()) { "  0x{0:X6}  {1}" -f $kv.Key, $kv.Value }
$frames = @(
    @{ n = '#0 (innermost, spinning)'; r = [PeWhere]::Rva('CreateAudioReverbV2_8', 0xe8f5) },
    @{ n = '#1'; r = [PeWhere]::Rva('XAudio2CreateWithSharedContexts', 0x19b13) },
    @{ n = '#2'; r = [PeWhere]::Rva('XAudio2CreateWithSharedContexts', 0x14ec7) },
    @{ n = '#3 (called from managed code)'; r = [PeWhere]::Rva('XAudio2CreateWithSharedContexts', 0x62bc) })
""; "frames:"
foreach ($f in $frames) { "  $($f.n): " + [PeWhere]::Describe($f.r); $s = [PeWhere]::FuncStart($f.r); [PeWhere]::Vtables($s).TrimEnd(); "    direct callers: " + [PeWhere]::Callers($s) }
""; "which exports can reach each frame's function through direct calls (depth):"
foreach ($kv in [PeWhere]::Exports.GetEnumerator()) { $reach = [PeWhere]::Reach($kv.Key, 8); $hits = foreach ($f in $frames) { $s = [PeWhere]::FuncStart($f.r); if ($reach.ContainsKey($s)) { "$($f.n.Substring(0,2))@$($reach[$s])" } }; if ($hits) { "  {0,-34} reaches {1}" -f $kv.Value, ($hits -join ' ') } }
