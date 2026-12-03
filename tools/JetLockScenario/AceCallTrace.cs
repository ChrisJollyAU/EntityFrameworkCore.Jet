using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace JetLockScenario;

/// <summary>
///     Records, inside this process, the file API calls the ACE modules make: the import-table slots of every
///     module that is not Windows', .NET's or this tool's own are pointed at the hooks below, which call the real
///     function, note what was asked and what came back, and return the real result and last-error unchanged.
/// </summary>
/// <remarks>
///     The rows are written as a Process Monitor CSV export is (same columns, operation names and <c>Detail</c>
///     wording), so <c>tools/JetLockTrace</c> decodes the file as it decodes a capture. Rows are kept in memory
///     and written by <see cref="Flush" />, never from inside a hook, so a hook costs ACE no file I/O.
/// </remarks>
internal static unsafe class AceCallTrace
{
    private readonly record struct Row(
        long Time, long Elapsed, int Tid, string Operation, string Path, string Result, string Detail);

    private readonly record struct Patched(nint Slot, nint Original);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<nint, string?> Handles = [];
    private static readonly HashSet<nint> SeenModules = [];
    private static readonly List<Patched> PatchedSlots = [];
    private static readonly string ProcessName = Path.GetFileName(Environment.ProcessPath ?? "jetlockscenario.exe");
    private static readonly string Pid = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
    private static List<Row> _rows = [];
    private static StreamWriter? _writer;
    private static StreamWriter? _hookReport;
    private static Dictionary<string, nint>? _hooks;

    /// <summary>Whether a trace file is open.</summary>
    public static bool Active => _writer is not null;

    /// <summary>Creates the trace file (and <c>&lt;file&gt;.hooks.txt</c>, the list of imports found and hooked).</summary>
    public static void Start(string traceFile)
    {
        _writer = new StreamWriter(
            new FileStream(traceFile, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
        _writer.WriteLine("\"Time of Day\",\"Process Name\",\"PID\",\"TID\",\"Operation\",\"Path\",\"Result\",\"Detail\",\"Duration\"");
        _writer.Flush();
        _hookReport = new StreamWriter(traceFile + ".hooks.txt", append: false);

        _hooks = new Dictionary<string, nint>(StringComparer.Ordinal)
        {
            ["CreateFileW"] = (nint)(delegate* unmanaged[Stdcall]<char*, uint, uint, void*, uint, uint, nint, nint>)&CreateFileWHook,
            ["CreateFileA"] = (nint)(delegate* unmanaged[Stdcall]<byte*, uint, uint, void*, uint, uint, nint, nint>)&CreateFileAHook,
            ["ReadFile"] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, NativeOverlapped*, int>)&ReadFileHook,
            ["WriteFile"] = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, NativeOverlapped*, int>)&WriteFileHook,
            ["LockFile"] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, int>)&LockFileHook,
            ["LockFileEx"] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, NativeOverlapped*, int>)&LockFileExHook,
            ["UnlockFile"] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, uint, uint, uint, int>)&UnlockFileHook,
            ["UnlockFileEx"] = (nint)(delegate* unmanaged[Stdcall]<nint, uint, uint, uint, NativeOverlapped*, int>)&UnlockFileExHook,
            ["SetFilePointer"] = (nint)(delegate* unmanaged[Stdcall]<nint, int, int*, uint, uint>)&SetFilePointerHook,
            ["SetFilePointerEx"] = (nint)(delegate* unmanaged[Stdcall]<nint, long, long*, uint, int>)&SetFilePointerExHook,
            ["SetEndOfFile"] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&SetEndOfFileHook,
            ["FlushFileBuffers"] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&FlushFileBuffersHook,
            ["GetFileSize"] = (nint)(delegate* unmanaged[Stdcall]<nint, uint*, uint>)&GetFileSizeHook,
            ["GetFileSizeEx"] = (nint)(delegate* unmanaged[Stdcall]<nint, long*, int>)&GetFileSizeExHook,
            ["DeleteFileW"] = (nint)(delegate* unmanaged[Stdcall]<char*, int>)&DeleteFileWHook,
            ["DeleteFileA"] = (nint)(delegate* unmanaged[Stdcall]<byte*, int>)&DeleteFileAHook,
            ["CloseHandle"] = (nint)(delegate* unmanaged[Stdcall]<nint, int>)&CloseHandleHook,
        };
        if (ComputerName is not null)
        {
            _hooks["GetComputerNameA"] = (nint)(delegate* unmanaged[Stdcall]<byte*, uint*, int>)&GetComputerNameAHook;
        }
    }

    /// <summary>
    ///     The bytes ACE is given as the computer name (<c>GetComputerNameA</c>) in place of the machine's, when set
    ///     before <see cref="Start" />: the one call whose answer the tracer changes, to measure what ACE writes into
    ///     its lock-file record for a name this machine does not have.
    /// </summary>
    public static byte[]? ComputerName { get; set; }

    /// <summary>
    ///     When set to <c>n</c> above zero, the tracer deletes the lock file right after ACE's <c>n</c>th close of a
    ///     handle on it: what another user's close does between ACE's open-or-create of the lock file and its open.
    /// </summary>
    public static int DeleteAfterCloses { get; set; }

    /// <summary>
    ///     Called, inside the hook, right after each unlock ACE makes, with the range's offset: another user's lock
    ///     landing between two of ACE's calls (the scenario's <c>on-unlock</c>).
    /// </summary>
    public static Action<long>? AfterUnlock { get; set; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetComputerNameAHook(byte* buffer, uint* size)
    {
        byte[] name = ComputerName!;
        uint room = *size;
        lock (Gate)
        {
            _rows.Add(new Row(Now(), 0, (int)Kernel32.GetCurrentThreadId(), "GetComputerNameA", "", "SUCCESS",
                $"Buffer: {room}, Given: {Convert.ToHexString(name)}"));
        }

        if (room <= name.Length)
        {
            // As Windows answers a buffer too small: the size needed, the terminator included.
            *size = (uint)name.Length + 1;
            Marshal.SetLastSystemError(111 /* ERROR_BUFFER_OVERFLOW */);
            return 0;
        }

        name.CopyTo(new Span<byte>(buffer, name.Length));
        buffer[name.Length] = 0;
        *size = (uint)name.Length;
        return 1;
    }

    /// <summary>
    ///     Hooks the imports of every module loaded since the last call, and returns the names of the modules in
    ///     which at least one import was hooked this time.
    /// </summary>
    public static List<string> HookLoadedModules()
    {
        List<string> hooked = [];
        if (_hooks is null)
        {
            return hooked;
        }

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using Process self = Process.GetCurrentProcess();
        foreach (ProcessModule module in self.Modules)
        {
            string path = module.FileName;
            if (!SeenModules.Add(module.BaseAddress)
                || path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)
                || path.Contains(@"\dotnet\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _hookReport!.WriteLine(path);
            int count = HookModule((byte*)module.BaseAddress);
            if (count > 0)
            {
                hooked.Add($"{Path.GetFileName(path)} ({count})");
            }
        }

        _hookReport!.Flush();
        return hooked;
    }

    private static int HookModule(byte* image)
    {
        byte* nt = image + *(int*)(image + 0x3C);
        byte* optional = nt + 24;
        bool pe32Plus = *(ushort*)optional == 0x20B;
        uint* directories = (uint*)(optional + (pe32Plus ? 112 : 96));
        int count = 0;

        // Directory 1: the import table. 20-byte descriptors: name table at +0, DLL name at +12, address table at +16.
        if (directories[2] != 0)
        {
            for (byte* d = image + directories[2]; *(uint*)(d + 12) != 0; d += 20)
            {
                uint names = *(uint*)d;
                if (names != 0)
                {
                    count += HookThunks(image, new string((sbyte*)(image + *(uint*)(d + 12))), names, *(uint*)(d + 16), "");
                }
            }
        }

        // Directory 13: the delay-load table. 32-byte descriptors, RVA-based when attribute bit 0 is set: DLL name
        // at +4, address table at +12, name table at +16. A slot hooked before its first call never reaches the
        // delay-load helper; the hook calls the real function itself.
        if (directories[26] != 0)
        {
            for (byte* d = image + directories[26]; *(uint*)(d + 4) != 0; d += 32)
            {
                if ((*(uint*)d & 1) != 0 && *(uint*)(d + 16) != 0)
                {
                    count += HookThunks(
                        image, new string((sbyte*)(image + *(uint*)(d + 4))), *(uint*)(d + 16), *(uint*)(d + 12), " (delay)");
                }
            }
        }

        return count;
    }

    private static int HookThunks(byte* image, string dll, uint nameTable, uint addressTable, string note)
    {
        int count = 0;
        nint* name = (nint*)(image + nameTable);
        nint* slot = (nint*)(image + addressTable);
        for (; *name != 0; name++, slot++)
        {
            if (*name < 0)
            {
                continue; // by ordinal
            }

            string function = new((sbyte*)(image + *name + 2));
            bool hook = _hooks!.TryGetValue(function, out nint target);
            _hookReport!.WriteLine($"    {dll}!{function}{note}{(hook ? "  [HOOKED]" : "")}");
            if (!hook || *slot == target)
            {
                continue;
            }

            if (Kernel32.VirtualProtect(slot, (nuint)sizeof(nint), 0x04 /* PAGE_READWRITE */, out uint old))
            {
                PatchedSlots.Add(new Patched((nint)slot, *slot));
                *slot = target;
                Kernel32.VirtualProtect(slot, (nuint)sizeof(nint), old, out _);
                count++;
            }
        }

        return count;
    }

    /// <summary>Puts every hooked import back, so nothing calls into managed code while the process ends.</summary>
    public static void Unhook()
    {
        foreach (Patched p in PatchedSlots)
        {
            if (Kernel32.VirtualProtect((void*)p.Slot, (nuint)sizeof(nint), 0x04, out uint old))
            {
                *(nint*)p.Slot = p.Original;
                Kernel32.VirtualProtect((void*)p.Slot, (nuint)sizeof(nint), old, out _);
            }
        }

        PatchedSlots.Clear();
    }

    /// <summary>Adds a scenario marker row: what a ProcMon capture shows for the marker's probe of a missing file.</summary>
    public static void Marker(string path)
    {
        if (Active)
        {
            Add(Now(), Stopwatch.GetTimestamp(), "CreateFile", path, "NAME NOT FOUND", "Marker");
        }
    }

    /// <summary>Writes the rows recorded so far to the trace file.</summary>
    public static void Flush()
    {
        if (_writer is null)
        {
            return;
        }

        List<Row> rows;
        lock (Gate)
        {
            rows = _rows;
            _rows = [];
        }

        StringBuilder sb = new();
        foreach (Row r in rows)
        {
            sb.Clear();
            sb.Append('"').Append(DateTime.FromFileTime(r.Time).ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
            sb.Append("\",\"").Append(ProcessName).Append("\",\"").Append(Pid).Append("\",\"").Append(r.Tid);
            sb.Append("\",\"").Append(r.Operation).Append("\",\"").Append(r.Path.Replace("\"", "\"\""));
            sb.Append("\",\"").Append(r.Result).Append("\",\"").Append(r.Detail.Replace("\"", "\"\""));
            sb.Append("\",\"").Append(Stopwatch.GetElapsedTime(0, r.Elapsed).TotalSeconds.ToString("F7", CultureInfo.InvariantCulture));
            sb.Append('"');
            _writer.WriteLine(sb);
        }

        _writer.Flush();
    }

    /// <summary>Merges trace files into one, in time order (the time of day; a run across midnight is not handled).</summary>
    public static void Merge(string output, IEnumerable<string> inputs)
    {
        string? header = null;
        List<string> rows = [];
        foreach (string input in inputs)
        {
            string[] lines = File.ReadAllLines(input);
            if (lines.Length > 0)
            {
                header ??= lines[0];
                rows.AddRange(lines.AsSpan(1));
            }
        }

        // The first field is the quoted time, fixed width, so the lines order as their times do. Stable, so one
        // process's rows keep their order.
        IEnumerable<string> ordered = rows.Order(Comparer<string>.Create(
            (a, b) => string.CompareOrdinal(a, 0, b, 0, 18)));
        File.WriteAllLines(output, header is null ? [] : ordered.Prepend(header), new UTF8Encoding(false));
    }

    // -----------------------------------------------------------------------------------------------------------

    private static long Now()
    {
        Kernel32.GetSystemTimePreciseAsFileTime(out long time);
        return time;
    }

    private static void Add(long time, long started, string operation, string path, string result, string detail)
    {
        Row row = new(
            time, Stopwatch.GetTimestamp() - started, (int)Kernel32.GetCurrentThreadId(), operation, path, result, detail);
        lock (Gate)
        {
            _rows.Add(row);
        }
    }

    /// <summary>The path of a disk-file handle, or null for any other handle.</summary>
    private static string? PathOf(nint handle)
    {
        lock (Gate)
        {
            if (Handles.TryGetValue(handle, out string? known))
            {
                return known;
            }
        }

        string? path = null;
        if (Kernel32.GetFileType(handle) == 1 /* FILE_TYPE_DISK */)
        {
            char* buffer = stackalloc char[1024];
            uint length = Kernel32.GetFinalPathNameByHandleW(handle, buffer, 1024, 0);
            if (length is > 0 and < 1024)
            {
                path = Clean(new string(buffer, 0, (int)length));
            }
        }

        lock (Gate)
        {
            Handles[handle] = path;
        }

        return path;
    }

    private static string Clean(string path)
        => path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
            : path;

    private static string FullPath(string name)
    {
        try
        {
            return Path.GetFullPath(Clean(name));
        }
        catch (Exception)
        {
            return name;
        }
    }

    private static string Outcome(bool ok, int error)
        => ok
            ? "SUCCESS"
            : error switch
            {
                2 => "NAME NOT FOUND",
                3 => "PATH NOT FOUND",
                5 => "ACCESS DENIED",
                32 => "SHARING VIOLATION",
                33 => "NOT GRANTED", // ERROR_LOCK_VIOLATION: ProcMon's wording for a refused byte-range lock
                38 => "END OF FILE",
                80 => "NAME COLLISION",
                158 => "RANGE NOT LOCKED",
                997 => "PENDING",
                _ => $"ERROR {error}",
            };

    private static string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static string Hex(byte* data, uint length)
    {
        if (data is null || length == 0)
        {
            return "";
        }

        int count = (int)Math.Min(length, 32);
        return ", Data: " + Convert.ToHexString(new ReadOnlySpan<byte>(data, count)) + (length > 32 ? "..." : "");
    }

    private static long Position(nint handle)
        => Kernel32.SetFilePointerEx(handle, 0, out long position, 1 /* FILE_CURRENT */) ? position : -1;

    private static long OffsetOf(NativeOverlapped* overlapped)
        => ((long)(uint)overlapped->OffsetHigh << 32) | (uint)overlapped->OffsetLow;

    private static long Wide(uint low, uint high) => ((long)high << 32) | low;

    // ---- the hooks: call the real function, record, hand back its result and last-error ---------------------

    private static nint Created(long time, long started, string name, uint access, uint share, uint disposition, uint flags, nint handle, int error)
    {
        try
        {
            string path = FullPath(name);
            bool ok = handle != -1;
            if (ok)
            {
                lock (Gate)
                {
                    Handles[handle] = path;
                }
            }

            string dispositionName = disposition switch
            {
                1 => "Create", 2 => "OverwriteIf", 3 => "Open", 4 => "OpenIf", 5 => "Overwrite", _ => disposition.ToString(CultureInfo.InvariantCulture),
            };
            string shareName = share == 0
                ? "None"
                : string.Join(", ", new[] { (share & 1) != 0 ? "Read" : null, (share & 2) != 0 ? "Write" : null, (share & 4) != 0 ? "Delete" : null }.Where(s => s is not null));
            Add(time, started, "CreateFile", path, Outcome(ok, error),
                $"Desired Access: 0x{access:X8}, Disposition: {dispositionName}, Flags: 0x{flags:X8}, ShareMode: {shareName}"
                + (ok ? $", Handle: 0x{handle:X}" : ""));
        }
        catch (Exception)
        {
            // A hook never lets its own failure reach ACE.
        }

        Marshal.SetLastSystemError(error);
        return handle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint CreateFileWHook(char* name, uint access, uint share, void* security, uint disposition, uint flags, nint template)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        nint handle = Kernel32.CreateFileW(name, access, share, security, disposition, flags, template);
        return Created(time, started, new string(name), access, share, disposition, flags, handle, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint CreateFileAHook(byte* name, uint access, uint share, void* security, uint disposition, uint flags, nint template)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        nint handle = Kernel32.CreateFileA(name, access, share, security, disposition, flags, template);
        return Created(time, started, Marshal.PtrToStringAnsi((nint)name) ?? "", access, share, disposition, flags, handle, Marshal.GetLastPInvokeError());
    }

    private static int Transferred(long time, long started, string operation, nint handle, string? path, long offset, byte* buffer, uint length, uint* done, NativeOverlapped* overlapped, bool ok, int error)
    {
        try
        {
            if (path is not null)
            {
                uint moved = !ok ? 0 : done is not null ? *done : overlapped is not null ? (uint)overlapped->InternalHigh : length;
                Add(time, started, operation, path, Outcome(ok, error),
                    $"Offset: {N(offset)}, Length: {N(length)}, Bytes: {N(moved)}{Hex(buffer, moved)}"
                    + (overlapped is not null ? ", Overlapped" : "") + $", Handle: 0x{handle:X}");
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(error);
        return ok ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ReadFileHook(nint handle, byte* buffer, uint length, uint* read, NativeOverlapped* overlapped)
    {
        string? path = PathOf(handle);
        long offset = path is null ? 0 : overlapped is not null ? OffsetOf(overlapped) : Position(handle);
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.ReadFile(handle, buffer, length, read, overlapped);
        return Transferred(time, started, "ReadFile", handle, path, offset, buffer, length, read, overlapped, ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int WriteFileHook(nint handle, byte* buffer, uint length, uint* written, NativeOverlapped* overlapped)
    {
        string? path = PathOf(handle);
        long offset = path is null ? 0 : overlapped is not null ? OffsetOf(overlapped) : Position(handle);
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.WriteFile(handle, buffer, length, written, overlapped);
        return Transferred(time, started, "WriteFile", handle, path, offset, buffer, length, written, overlapped, ok, Marshal.GetLastPInvokeError());
    }

    private static int Ranged(long time, long started, string operation, nint handle, string detail, bool ok, int error)
    {
        try
        {
            if (PathOf(handle) is { } path)
            {
                Add(time, started, operation, path, Outcome(ok, error), $"{detail}, Handle: 0x{handle:X}");
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(error);
        return ok ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int LockFileHook(nint handle, uint offsetLow, uint offsetHigh, uint lengthLow, uint lengthHigh)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.LockFile(handle, offsetLow, offsetHigh, lengthLow, lengthHigh);
        return Ranged(time, started, "LockFile", handle,
            $"Exclusive: True, Offset: {N(Wide(offsetLow, offsetHigh))}, Length: {N(Wide(lengthLow, lengthHigh))}, Fail Immediately: True, Api: LockFile",
            ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int LockFileExHook(nint handle, uint flags, uint reserved, uint lengthLow, uint lengthHigh, NativeOverlapped* overlapped)
    {
        long offset = overlapped is null ? 0 : OffsetOf(overlapped);
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.LockFileEx(handle, flags, reserved, lengthLow, lengthHigh, overlapped);
        return Ranged(time, started, "LockFile", handle,
            $"Exclusive: {(flags & 2) != 0}, Offset: {N(offset)}, Length: {N(Wide(lengthLow, lengthHigh))}, Fail Immediately: {(flags & 1) != 0}",
            ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int UnlockFileHook(nint handle, uint offsetLow, uint offsetHigh, uint lengthLow, uint lengthHigh)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.UnlockFile(handle, offsetLow, offsetHigh, lengthLow, lengthHigh);
        int error = Marshal.GetLastPInvokeError();
        AfterUnlock?.Invoke(Wide(offsetLow, offsetHigh));
        return Ranged(time, started, "UnlockFileSingle", handle,
            $"Offset: {N(Wide(offsetLow, offsetHigh))}, Length: {N(Wide(lengthLow, lengthHigh))}, Api: UnlockFile",
            ok, error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int UnlockFileExHook(nint handle, uint reserved, uint lengthLow, uint lengthHigh, NativeOverlapped* overlapped)
    {
        long offset = overlapped is null ? 0 : OffsetOf(overlapped);
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.UnlockFileEx(handle, reserved, lengthLow, lengthHigh, overlapped);
        int error = Marshal.GetLastPInvokeError();
        AfterUnlock?.Invoke(offset);
        return Ranged(time, started, "UnlockFileSingle", handle,
            $"Offset: {N(offset)}, Length: {N(Wide(lengthLow, lengthHigh))}", ok, error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint SetFilePointerHook(nint handle, int distanceLow, int* distanceHigh, uint method)
    {
        long distance = distanceHigh is null ? distanceLow : ((long)*distanceHigh << 32) | (uint)distanceLow;
        long time = Now(), started = Stopwatch.GetTimestamp();
        uint low = Kernel32.SetFilePointer(handle, distanceLow, distanceHigh, method);
        int error = Marshal.GetLastPInvokeError();
        bool ok = low != uint.MaxValue || error == 0;
        long position = distanceHigh is null ? low : ((long)*distanceHigh << 32) | low;
        Ranged(time, started, "SetPositionInformationFile", handle,
            $"Method: {method}, Distance: {N(distance)}, Position: {N(ok ? position : -1)}", ok, error);
        return low;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetFilePointerExHook(nint handle, long distance, long* newPosition, uint method)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.SetFilePointerEx(handle, distance, out long position, method);
        int error = Marshal.GetLastPInvokeError();
        if (ok && newPosition is not null)
        {
            *newPosition = position;
        }

        return Ranged(time, started, "SetPositionInformationFile", handle,
            $"Method: {method}, Distance: {N(distance)}, Position: {N(ok ? position : -1)}", ok, error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetEndOfFileHook(nint handle)
    {
        long position = PathOf(handle) is null ? 0 : Position(handle);
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.SetEndOfFile(handle);
        return Ranged(time, started, "SetEndOfFileInformationFile", handle, $"EndOfFile: {N(position)}", ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int FlushFileBuffersHook(nint handle)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.FlushFileBuffers(handle);
        return Ranged(time, started, "FlushBuffersFile", handle, "", ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint GetFileSizeHook(nint handle, uint* high)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        uint low = Kernel32.GetFileSize(handle, high);
        int error = Marshal.GetLastPInvokeError();
        bool ok = low != uint.MaxValue || error == 0;
        Ranged(time, started, "QueryStandardInformationFile", handle,
            $"EndOfFile: {N(Wide(low, high is null ? 0 : *high))}", ok, error);
        return low;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetFileSizeExHook(nint handle, long* size)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.GetFileSizeEx(handle, size);
        return Ranged(time, started, "QueryStandardInformationFile", handle,
            $"EndOfFile: {N(ok && size is not null ? *size : -1)}", ok, Marshal.GetLastPInvokeError());
    }

    private static int Deleted(long time, long started, string name, bool ok, int error)
    {
        try
        {
            Add(time, started, "SetDispositionInformationFile", FullPath(name), Outcome(ok, error), "Delete: True");
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(error);
        return ok ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DeleteFileWHook(char* name)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.DeleteFileW(name);
        return Deleted(time, started, new string(name), ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int DeleteFileAHook(byte* name)
    {
        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.DeleteFileA(name);
        return Deleted(time, started, Marshal.PtrToStringAnsi((nint)name) ?? "", ok, Marshal.GetLastPInvokeError());
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CloseHandleHook(nint handle)
    {
        string? path;
        lock (Gate)
        {
            Handles.Remove(handle, out path);
        }

        long time = Now(), started = Stopwatch.GetTimestamp();
        bool ok = Kernel32.CloseHandle(handle);
        int error = Marshal.GetLastPInvokeError();
        try
        {
            if (path is not null)
            {
                Add(time, started, "CloseFile", path, Outcome(ok, error), $"Handle: 0x{handle:X}");
                if (DeleteAfterCloses > 0 && (path.EndsWith(".laccdb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ldb", StringComparison.OrdinalIgnoreCase))
                    && --DeleteAfterCloses == 0)
                {
                    // Another user's close deleting the lock file between ACE's two opens of it.
                    File.Delete(path);
                    Add(Now(), Stopwatch.GetTimestamp(), "(tool) deleted", path, "SUCCESS", "");
                }
            }
        }
        catch (Exception)
        {
        }

        Marshal.SetLastSystemError(error);
        return ok ? 1 : 0;
    }

    private static class Kernel32
    {
        private const string Dll = "kernel32.dll";

        [DllImport(Dll, SetLastError = true)]
        public static extern nint CreateFileW(char* name, uint access, uint share, void* security, uint disposition, uint flags, nint template);

        [DllImport(Dll, SetLastError = true)]
        public static extern nint CreateFileA(byte* name, uint access, uint share, void* security, uint disposition, uint flags, nint template);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadFile(nint handle, byte* buffer, uint length, uint* read, NativeOverlapped* overlapped);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteFile(nint handle, byte* buffer, uint length, uint* written, NativeOverlapped* overlapped);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool LockFile(nint handle, uint offsetLow, uint offsetHigh, uint lengthLow, uint lengthHigh);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool LockFileEx(nint handle, uint flags, uint reserved, uint lengthLow, uint lengthHigh, NativeOverlapped* overlapped);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnlockFile(nint handle, uint offsetLow, uint offsetHigh, uint lengthLow, uint lengthHigh);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnlockFileEx(nint handle, uint reserved, uint lengthLow, uint lengthHigh, NativeOverlapped* overlapped);

        [DllImport(Dll, SetLastError = true)]
        public static extern uint SetFilePointer(nint handle, int distanceLow, int* distanceHigh, uint method);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFilePointerEx(nint handle, long distance, out long position, uint method);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetEndOfFile(nint handle);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool FlushFileBuffers(nint handle);

        [DllImport(Dll, SetLastError = true)]
        public static extern uint GetFileSize(nint handle, uint* high);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileSizeEx(nint handle, long* size);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteFileW(char* name);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteFileA(byte* name);

        [DllImport(Dll, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(nint handle);

        [DllImport(Dll)]
        public static extern uint GetFileType(nint handle);

        [DllImport(Dll)]
        public static extern uint GetFinalPathNameByHandleW(nint handle, char* buffer, uint size, uint flags);

        [DllImport(Dll)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool VirtualProtect(void* address, nuint size, uint protection, out uint oldProtection);

        [DllImport(Dll)]
        public static extern uint GetCurrentThreadId();

        [DllImport(Dll)]
        public static extern void GetSystemTimePreciseAsFileTime(out long time);
    }
}
