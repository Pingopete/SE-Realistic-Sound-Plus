param([int[]]$ThreadIds = @(), [int]$Top = 6)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices; using System.Text; using System.Collections.Generic; using System.Diagnostics;
public static class RspNative {
  [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
  [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
  [DllImport("kernel32.dll")] static extern uint SuspendThread(IntPtr h);
  [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr h);
  [DllImport("kernel32.dll", SetLastError=true)] static extern bool GetThreadContext(IntPtr h, IntPtr ctx);
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32.dll", CharSet=CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr h, string name);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr LoadLibraryW(string n);
  [DllImport("dbghelp.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool SymInitializeW(IntPtr hProcess, string path, bool invade);
  [DllImport("dbghelp.dll")] static extern uint SymSetOptions(uint o);
  [DllImport("dbghelp.dll")] static extern bool SymCleanup(IntPtr hProcess);
  [DllImport("dbghelp.dll", SetLastError=true)] static extern bool StackWalk64(uint machine, IntPtr hProcess, IntPtr hThread, IntPtr frame, IntPtr ctx, IntPtr readMem, IntPtr funcTableAccess, IntPtr getModuleBase, IntPtr translate);
  [DllImport("dbghelp.dll", SetLastError=true)] static extern bool SymFromAddr(IntPtr hProcess, ulong addr, out ulong disp, IntPtr symbol);
  [DllImport("advapi32.dll", SetLastError=true)] static extern IntPtr OpenThreadWaitChainSession(uint flags, IntPtr callback);
  [DllImport("advapi32.dll")] static extern void CloseThreadWaitChainSession(IntPtr h);
  [DllImport("advapi32.dll", SetLastError=true)] static extern bool GetThreadWaitChain(IntPtr h, IntPtr ctx, uint flags, uint tid, ref uint count, IntPtr nodes, out int isCycle);

  static IntPtr _proc; static List<KeyValuePair<ulong, KeyValuePair<ulong,string>>> _mods = new List<KeyValuePair<ulong, KeyValuePair<ulong,string>>>();
  public static void Open(int pid) {
    _proc = OpenProcess(0x410, false, pid);
    if (_proc == IntPtr.Zero) throw new Exception("OpenProcess failed " + Marshal.GetLastWin32Error());
    SymSetOptions(0x4 | 0x2 | 0x10);
    SymInitializeW(_proc, null, true);
    foreach (ProcessModule m in Process.GetProcessById(pid).Modules)
      _mods.Add(new KeyValuePair<ulong, KeyValuePair<ulong,string>>((ulong)m.BaseAddress.ToInt64(), new KeyValuePair<ulong,string>((ulong)m.ModuleMemorySize, m.ModuleName)));
  }
  public static void Close() { if (_proc != IntPtr.Zero) { SymCleanup(_proc); CloseHandle(_proc); _proc = IntPtr.Zero; } }
  static string Describe(ulong addr) {
    string mod = null; ulong off = 0;
    foreach (var m in _mods) if (addr >= m.Key && addr < m.Key + m.Value.Key) { mod = m.Value.Value; off = addr - m.Key; break; }
    string sym = null;
    IntPtr buf = Marshal.AllocHGlobal(88 + 512);
    try {
      for (int i = 0; i < 88 + 512; i++) Marshal.WriteByte(buf, i, 0);
      Marshal.WriteInt32(buf, 0, 88); Marshal.WriteInt32(buf, 80, 500);
      ulong disp;
      if (SymFromAddr(_proc, addr, out disp, buf)) sym = Marshal.PtrToStringAnsi(new IntPtr(buf.ToInt64() + 84)) + "+0x" + disp.ToString("x");
    } finally { Marshal.FreeHGlobal(buf); }
    if (mod == null) return "<dynamic/JIT code> 0x" + addr.ToString("x");
    return mod + "!" + (sym ?? ("+0x" + off.ToString("x")));
  }
  public static string[] Walk(uint tid, int max) {
    var result = new List<string>();
    IntPtr th = OpenThread(0x4A, false, tid);
    if (th == IntPtr.Zero) return new[] { "OpenThread failed " + Marshal.GetLastWin32Error() };
    IntPtr raw = Marshal.AllocHGlobal(1232 + 32); IntPtr ctx = new IntPtr((raw.ToInt64() + 15) & ~15L);
    IntPtr frame = Marshal.AllocHGlobal(512);
    IntPtr dbghelp = LoadLibraryW("dbghelp.dll");
    IntPtr fta = GetProcAddress(dbghelp, "SymFunctionTableAccess64"); IntPtr gmb = GetProcAddress(dbghelp, "SymGetModuleBase64");
    bool suspended = false;
    try {
      for (int i = 0; i < 1232; i++) Marshal.WriteByte(ctx, i, 0);
      for (int i = 0; i < 512; i++) Marshal.WriteByte(frame, i, 0);
      if (SuspendThread(th) == 0xFFFFFFFF) return new[] { "SuspendThread failed" };
      suspended = true;
      Marshal.WriteInt32(ctx, 0x30, 0x10000B);
      if (!GetThreadContext(th, ctx)) return new[] { "GetThreadContext failed " + Marshal.GetLastWin32Error() };
      long rip = Marshal.ReadInt64(ctx, 0xF8), rsp = Marshal.ReadInt64(ctx, 0x98), rbp = Marshal.ReadInt64(ctx, 0xA0);
      Marshal.WriteInt64(frame, 0, rip);  Marshal.WriteInt32(frame, 12, 3);
      Marshal.WriteInt64(frame, 32, rbp); Marshal.WriteInt32(frame, 44, 3);
      Marshal.WriteInt64(frame, 48, rsp); Marshal.WriteInt32(frame, 60, 3);
      for (int i = 0; i < max; i++) {
        if (!StackWalk64(0x8664, _proc, th, frame, ctx, IntPtr.Zero, fta, gmb, IntPtr.Zero)) break;
        ulong pc = (ulong)Marshal.ReadInt64(frame, 0);
        if (pc == 0) break;
        result.Add(Describe(pc));
      }
    } finally {
      if (suspended) ResumeThread(th);
      CloseHandle(th); Marshal.FreeHGlobal(raw); Marshal.FreeHGlobal(frame);
    }
    return result.ToArray();
  }
  public static string[] WaitChain(uint tid) {
    var result = new List<string>();
    IntPtr h = OpenThreadWaitChainSession(0, IntPtr.Zero);
    if (h == IntPtr.Zero) return new[] { "OpenThreadWaitChainSession failed " + Marshal.GetLastWin32Error() };
    const int NodeSize = 280; uint count = 16; IntPtr nodes = Marshal.AllocHGlobal(NodeSize * 16);
    try {
      for (int i = 0; i < NodeSize * 16; i++) Marshal.WriteByte(nodes, i, 0);
      int cycle;
      if (!GetThreadWaitChain(h, IntPtr.Zero, 7, tid, ref count, nodes, out cycle)) return new[] { "GetThreadWaitChain failed " + Marshal.GetLastWin32Error() };
      string[] types = { "?", "CriticalSection", "SendMessage", "Mutex", "Alpc", "Com", "ThreadWait", "ProcessWait", "Thread", "ComActivation", "Unknown", "SocketIo", "SmbIo" };
      string[] status = { "?", "NoAccess", "Running", "Blocked", "PidOnly", "PidOnlyRpcss", "Owned", "NotOwned", "Abandoned", "Unknown", "Error" };
      for (int i = 0; i < Math.Min(count, 16u); i++) {
        IntPtr n = new IntPtr(nodes.ToInt64() + i * NodeSize);
        int t = Marshal.ReadInt32(n, 0), s = Marshal.ReadInt32(n, 4);
        string tn = t >= 0 && t < types.Length ? types[t] : t.ToString(); string sn = s >= 0 && s < status.Length ? status[s] : s.ToString();
        if (t == 8) result.Add(tn + " tid=" + Marshal.ReadInt32(n, 12) + " " + sn + " waitMs=" + Marshal.ReadInt32(n, 16));
        else result.Add(tn + " " + sn + " '" + Marshal.PtrToStringUni(new IntPtr(n.ToInt64() + 8)) + "'");
      }
      if (cycle != 0) result.Add("** CYCLE (deadlock) **");
    } finally { Marshal.FreeHGlobal(nodes); CloseThreadWaitChainSession(h); }
    return result.ToArray();
  }
}
"@
$p = Get-Process -Name Legacy
$before = @{}; $p.Threads | ForEach-Object { $before[$_.Id] = $_.TotalProcessorTime.TotalMilliseconds }
Start-Sleep -Milliseconds 1500
$p.Refresh()
$busy = $p.Threads | ForEach-Object { [pscustomobject]@{ Id = $_.Id; Ms = [math]::Round($_.TotalProcessorTime.TotalMilliseconds - $before[$_.Id]); State = "$($_.ThreadState)"; Wait = $(if ($_.ThreadState -eq 'Wait') { "$($_.WaitReason)" } else { '' }) } } | Sort-Object Ms -Descending
$main = ($p.Threads | Sort-Object StartTime | Select-Object -First 1).Id
if ($ThreadIds.Count -eq 0) { $ThreadIds = @($main) + @($busy | Select-Object -First $Top | ForEach-Object Id) | Select-Object -Unique }
[RspNative]::Open($p.Id)
try {
  foreach ($tid in $ThreadIds) {
    $b = $busy | Where-Object Id -eq $tid
    "=== thread $tid  cpu=$($b.Ms)ms/1.5s  $($b.State) $($b.Wait)" + $(if ($tid -eq $main) { '  [first thread of process]' } else { '' })
    "  wait chain: " + (([RspNative]::WaitChain([uint32]$tid)) -join '  ->  ')
    $n = 0; foreach ($f in [RspNative]::Walk([uint32]$tid, 40)) { "    #$n $f"; $n++ }
  }
} finally { [RspNative]::Close() }
