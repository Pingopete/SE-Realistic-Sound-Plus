param([int]$ProcessId = 0, [int[]]$ThreadIds = @(), [int]$Slots = 6000, [int]$TopCpu = 2)
# Reads managed method names off the stacks of a (frozen) .NET Framework process without a debugger:
# loads the machine's own mscordacwks.dll, gives it a read-only view of the target, and asks it which
# JIT-compiled method each return-address-looking value on a thread's stack belongs to.
$ErrorActionPreference = 'Stop'
if ($ProcessId -eq 0) { $ProcessId = (Get-Process Legacy | Select-Object -First 1).Id }
Add-Type -TypeDefinition @"
using System; using System.Collections.Generic; using System.Diagnostics; using System.Runtime.InteropServices; using System.Text;

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3E11CCEE-D08B-43e5-AF01-32717A64DA03")]
public interface ICLRDataTarget {
    [PreserveSig] int GetMachineType(out uint machineType);
    [PreserveSig] int GetPointerSize(out uint pointerSize);
    [PreserveSig] int GetImageBase([MarshalAs(UnmanagedType.LPWStr)] string imagePath, out ulong baseAddress);
    [PreserveSig] int ReadVirtual(ulong address, IntPtr buffer, uint bytesRequested, out uint bytesRead);
    [PreserveSig] int WriteVirtual(ulong address, IntPtr buffer, uint bytesRequested, out uint bytesWritten);
    [PreserveSig] int GetTLSValue(uint threadID, uint index, out ulong value);
    [PreserveSig] int SetTLSValue(uint threadID, uint index, ulong value);
    [PreserveSig] int GetCurrentThreadID(out uint threadID);
    [PreserveSig] int GetThreadContext(uint threadID, uint contextFlags, uint contextSize, IntPtr context);
    [PreserveSig] int SetThreadContext(uint threadID, uint contextSize, IntPtr context);
    [PreserveSig] int Request(uint reqCode, uint inBufferSize, IntPtr inBuffer, uint outBufferSize, IntPtr outBuffer);
}

public sealed class RspDataTarget : ICLRDataTarget {
    readonly IntPtr _process; readonly ManagedStacks.Mod[] _mods;
    public RspDataTarget(IntPtr process, ManagedStacks.Mod[] mods) { _process = process; _mods = mods; }
    const int E_FAIL = unchecked((int)0x80004005), E_NOTIMPL = unchecked((int)0x80004001);
    public int GetMachineType(out uint machineType) { machineType = 0x8664; return 0; }
    public int GetPointerSize(out uint pointerSize) { pointerSize = 8; return 0; }
    public int GetImageBase(string imagePath, out ulong baseAddress) {
        baseAddress = 0; string want = System.IO.Path.GetFileName(imagePath);
        foreach (var m in _mods) if (string.Equals(m.Name, want, StringComparison.OrdinalIgnoreCase)) { baseAddress = m.Base; return 0; }
        return E_FAIL; }
    public int ReadVirtual(ulong address, IntPtr buffer, uint bytesRequested, out uint bytesRead) {
        IntPtr read; bytesRead = 0;
        if (!ManagedStacks.ReadProcessMemory(_process, (IntPtr)(long)address, buffer, (IntPtr)bytesRequested, out read)) return E_FAIL;
        bytesRead = (uint)read.ToInt64(); return 0; }
    public int WriteVirtual(ulong address, IntPtr buffer, uint bytesRequested, out uint bytesWritten) { bytesWritten = 0; return E_NOTIMPL; }
    public int GetTLSValue(uint threadID, uint index, out ulong value) { value = 0; return E_NOTIMPL; }
    public int SetTLSValue(uint threadID, uint index, ulong value) { return E_NOTIMPL; }
    public int GetCurrentThreadID(out uint threadID) { threadID = 0; return E_NOTIMPL; }
    public int GetThreadContext(uint threadID, uint contextFlags, uint contextSize, IntPtr context) { return E_NOTIMPL; }
    public int SetThreadContext(uint threadID, uint contextSize, IntPtr context) { return E_NOTIMPL; }
    public int Request(uint reqCode, uint inBufferSize, IntPtr inBuffer, uint outBufferSize, IntPtr outBuffer) { return E_NOTIMPL; }
}

public static class ManagedStacks {
    public struct Mod { public string Name; public ulong Base; public ulong Size; }
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32", SetLastError = true)] public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, IntPtr buf, IntPtr size, out IntPtr read);
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr OpenThread(uint access, bool inherit, uint tid);
    [DllImport("kernel32")] static extern uint SuspendThread(IntPtr h);
    [DllImport("kernel32")] static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetThreadContext(IntPtr h, IntPtr ctx);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int CreateInstanceFn(ref Guid iid, IntPtr target, out IntPtr iface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MdFromIpFn(IntPtr self, ulong ip, out ulong md);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int MdNameFn(IntPtr self, ulong md, uint count, IntPtr name, out uint needed);

    static IntPtr _sos; static MdFromIpFn _mdFromIp; static MdNameFn _mdName; static IntPtr _nameBuf;
    static Mod[] _mods; static IntPtr _process; static object _keepTarget;
    static readonly Dictionary<ulong, string> NameCache = new Dictionary<ulong, string>();

    public static string Open(int pid, string dacPath) {
        var mods = new List<Mod>();
        foreach (ProcessModule m in Process.GetProcessById(pid).Modules)
            mods.Add(new Mod { Name = m.ModuleName, Base = (ulong)m.BaseAddress.ToInt64(), Size = (ulong)m.ModuleMemorySize });
        _mods = mods.ToArray();
        _process = OpenProcess(0x0410, false, pid);
        if (_process == IntPtr.Zero) return "OpenProcess failed " + Marshal.GetLastWin32Error();
        IntPtr dac = LoadLibraryW(dacPath);
        if (dac == IntPtr.Zero) return "LoadLibrary dac failed " + Marshal.GetLastWin32Error();
        IntPtr fn = GetProcAddress(dac, "CLRDataCreateInstance");
        if (fn == IntPtr.Zero) return "no CLRDataCreateInstance";
        var create = (CreateInstanceFn)Marshal.GetDelegateForFunctionPointer(fn, typeof(CreateInstanceFn));
        var target = new RspDataTarget(_process, _mods); _keepTarget = target;
        IntPtr targetPtr = Marshal.GetComInterfaceForObject(target, typeof(ICLRDataTarget));
        Guid xclr = new Guid("5c552ab6-fc09-4cb3-8e36-22fa03c798b7"); IntPtr proc;
        int hr = create(ref xclr, targetPtr, out proc);
        if (hr != 0) return "CLRDataCreateInstance hr=0x" + hr.ToString("X8");
        Guid sosIid = new Guid("436f00f2-b42a-4b9f-870c-e73db66ae930");
        hr = Marshal.QueryInterface(proc, ref sosIid, out _sos);
        if (hr != 0) return "QI ISOSDacInterface hr=0x" + hr.ToString("X8");
        IntPtr vtbl = Marshal.ReadIntPtr(_sos);
        _mdFromIp = (MdFromIpFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, 21 * 8), typeof(MdFromIpFn));
        _mdName = (MdNameFn)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, 22 * 8), typeof(MdNameFn));
        _nameBuf = Marshal.AllocHGlobal(4096);
        return "ok modules=" + _mods.Length;
    }

    static string Native(ulong v) {
        for (int i = 0; i < _mods.Length; i++) if (v >= _mods[i].Base && v < _mods[i].Base + _mods[i].Size) return _mods[i].Name + "+0x" + (v - _mods[i].Base).ToString("X");
        return null; }

    static string Managed(ulong v) {
        if (v < 0x10000 || v > 0x7FFFFFFFFFFFUL) return null;
        ulong md; if (_mdFromIp(_sos, v, out md) != 0 || md == 0) return null;
        string name; if (NameCache.TryGetValue(md, out name)) return name;
        uint needed; int hr = _mdName(_sos, md, 2000, _nameBuf, out needed);
        name = hr == 0 ? Marshal.PtrToStringUni(_nameBuf) : "<md 0x" + md.ToString("X") + " name hr=0x" + hr.ToString("X8") + ">";
        NameCache[md] = name; return name; }

    public static string Thread(uint tid, int slots, bool showNative) {
        var sb = new StringBuilder();
        IntPtr th = OpenThread(0x0002 | 0x0008 | 0x0040, false, tid);
        if (th == IntPtr.Zero) return "thread " + tid + ": OpenThread failed " + Marshal.GetLastWin32Error();
        IntPtr raw = Marshal.AllocHGlobal(1232 + 32); IntPtr ctx = (IntPtr)((raw.ToInt64() + 15) & ~15L);
        for (int i = 0; i < 1232; i++) Marshal.WriteByte(ctx, i, 0);
        Marshal.WriteInt32(ctx, 0x30, 0x100003);
        SuspendThread(th);
        ulong rsp = 0, rip = 0; byte[] stack = null;
        try {
            if (!GetThreadContext(th, ctx)) return "thread " + tid + ": GetThreadContext failed " + Marshal.GetLastWin32Error();
            rsp = (ulong)Marshal.ReadInt64(ctx, 0x98); rip = (ulong)Marshal.ReadInt64(ctx, 0xF8);
            int bytes = slots * 8; IntPtr buf = Marshal.AllocHGlobal(bytes); IntPtr read;
            // The stack may end before 'slots' entries; shrink until the read succeeds.
            while (bytes >= 4096 && !ReadProcessMemory(_process, (IntPtr)(long)rsp, buf, (IntPtr)bytes, out read)) bytes -= 4096;
            if (bytes >= 4096) { stack = new byte[bytes]; Marshal.Copy(buf, stack, 0, bytes); }
            Marshal.FreeHGlobal(buf);
        } finally { ResumeThread(th); CloseHandle(th); Marshal.FreeHGlobal(raw); }
        sb.AppendLine("=== thread " + tid + "  rip=" + (Native(rip) ?? Managed(rip) ?? ("0x" + rip.ToString("X"))) + "  rsp=0x" + rsp.ToString("X"));
        if (stack == null) { sb.AppendLine("  (stack unreadable)"); return sb.ToString(); }
        string last = null; int shown = 0;
        for (int off = 0; off + 8 <= stack.Length; off += 8) {
            ulong v = BitConverter.ToUInt64(stack, off);
            if (v >= rsp && v < rsp + 0x200000) continue;                 // pointer into this stack
            string n = Native(v); string line = null;
            if (n != null) { if (showNative) line = "    " + n; }
            else { string m = Managed(v); if (m != null) line = "  M " + m; }
            if (line == null || line == last) continue;
            last = line; sb.AppendLine("  +" + off.ToString("X4") + line); if (++shown > 400) break;
        }
        return sb.ToString();
    }
}
"@
$dac = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\mscordacwks.dll'
"open: " + [ManagedStacks]::Open($ProcessId, $dac)
if ($ThreadIds.Count -eq 0) {
    $p = Get-Process -Id $ProcessId
    $before = @{}; foreach ($t in $p.Threads) { try { $before[$t.Id] = $t.TotalProcessorTime.TotalMilliseconds } catch {} }
    Start-Sleep -Milliseconds 1500
    $p = Get-Process -Id $ProcessId
    $busy = foreach ($t in $p.Threads) { try { [pscustomobject]@{ Id = $t.Id; Ms = $t.TotalProcessorTime.TotalMilliseconds - $before[$t.Id]; State = $t.ThreadState; Wait = $(if ($t.ThreadState -eq 'Wait') { $t.WaitReason } else { '' }) } } catch {} }
    $busy = $busy | Sort-Object Ms -Descending | Select-Object -First $TopCpu
    "busiest threads over 1.5 s: " + (($busy | ForEach-Object { "$($_.Id)=$([int]$_.Ms)ms" }) -join ', ')
    $ThreadIds = @($p.Threads[0].Id) + @($busy | ForEach-Object { $_.Id }) | Select-Object -Unique
}
foreach ($tid in $ThreadIds) { [ManagedStacks]::Thread([uint32]$tid, $Slots, $true) }
