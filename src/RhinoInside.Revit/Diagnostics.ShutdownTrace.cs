using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;

namespace RhinoInside.Revit
{
  static partial class Diagnostics
  {
    /// <summary>
    /// Breadcrumb trace for the Revit shutdown sequence.
    /// </summary>
    /// <remarks>
    /// Revit closes its journal ("finished recording journal file") before the process
    /// finishes tearing down, so WriteJournalComment is useless for anything that happens
    /// after <see cref="Core.OnShutdown"/> returns - which is exactly the window where
    /// Rhino.Inside crashes on exit. This writes to its own file instead, one
    /// open/append/close per line, so a breadcrumb survives even if the process dies on
    /// the very next instruction.
    /// </remarks>
    internal static class ShutdownTrace
    {
      #region Configuration
      /// <summary>Folder holding the trace log and any dumps we capture ourselves.</summary>
      public static string Folder { get; } = Path.Combine
      (
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RhinoInside.Revit", "Diagnostics"
      );

      public static string TraceFile { get; } = Path.Combine(Folder, "shutdown-trace.log");

      /// <summary>
      /// On by default. Set RhinoInside_ShutdownTrace to 0/off/no/false to disable.
      /// </summary>
      public static bool Enabled { get; } = IsEnabled();

      static bool IsEnabled()
      {
        var value = Environment.GetEnvironmentVariable("RhinoInside_ShutdownTrace");
        if (string.IsNullOrWhiteSpace(value)) return true;

        switch (value.Trim().ToLowerInvariant())
        {
          case "0": case "off": case "no": case "false": return false;
          default: return true;
        }
      }
      #endregion

      #region Writing
      static readonly object syncRoot = new object();
      static bool headerWritten;

      static string Timestamp => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

      /// <summary>Appends one line and flushes it all the way to disk before returning.</summary>
      public static void Write(string step, string detail = null)
      {
        if (!Enabled) return;

        try
        {
          lock (syncRoot)
          {
            Directory.CreateDirectory(Folder);
            if (!headerWritten) { headerWritten = true; WriteHeaderLines(); }
            Append(Format(step, detail));
          }
        }
        catch { /* tracing must never be the reason a shutdown fails */ }
      }

      /// <summary>Records a step that threw, with the full exception chain.</summary>
      public static void Fail(string step, Exception e)
      {
        var detail = new StringBuilder("FAILED ");
        for (var current = e; current is object; current = current.InnerException)
        {
          detail.Append(current.GetType().FullName).Append(": ").Append(current.Message);
          if (current.InnerException is object) detail.Append(" ---> ");
        }

        if (e?.StackTrace is string stack)
          detail.Append(Environment.NewLine).Append(Indent(stack));

        Write(step, detail.ToString());
      }

      static string Format(string step, string detail)
      {
        var line = $"{Timestamp}  pid {CurrentProcessId,-6} tid {GetCurrentThreadId(),-6}  {step}";
        return detail is null ? line : $"{line}  |  {detail}";
      }

      static string Indent(string text) =>
        "    " + text.Replace(Environment.NewLine, Environment.NewLine + "    ");

      static void Append(string line)
      {
        // Opened and closed per line, WriteThrough, so nothing sits in a buffer when we die.
        using (var stream = new FileStream(TraceFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 512, FileOptions.WriteThrough))
        using (var writer = new StreamWriter(stream, Encoding.UTF8))
          writer.WriteLine(line);
      }

      static void WriteHeaderLines()
      {
        Append(string.Empty);
        Append(new string('=', 100));
        Append(Format("session", $"Rhino.Inside.Revit {AddInVersion}"));

        try { Append(Format("session", $"Revit {Core.Host?.Services?.SubVersionNumber} ({Core.Host?.Services?.VersionBuild})")); }
        catch { }

        // Read off the loaded assembly rather than Core, so this stays usable even when
        // Rhino never came up (the RhinoCommon entry is simply absent then).
        try
        {
          foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
          {
            var name = assembly.GetName();
            if (string.Equals(name.Name, "RhinoCommon", StringComparison.OrdinalIgnoreCase))
            {
              Append(Format("session", $"RhinoCommon {name.Version} ({(assembly.IsDynamic ? "dynamic" : assembly.Location)})"));
              break;
            }
          }
        }
        catch { }

        try { Append(Format("session", $"process started {Process.GetCurrentProcess().StartTime:yyyy-MM-dd HH:mm:ss}")); }
        catch { }
      }

      static string AddInVersion
      {
        get
        {
          try { return typeof(ShutdownTrace).Assembly.GetName().Version?.ToString() ?? "unknown"; }
          catch { return "unknown"; }
        }
      }
      #endregion

      #region Scopes and guarded steps
      /// <summary>Traces entry and exit of a teardown stage, including how long it took.</summary>
      public static IDisposable Scope(string step, string detail = null) => new ScopeToken(step, detail);

      sealed class ScopeToken : IDisposable
      {
        readonly string step;
        readonly long started;

        public ScopeToken(string step, string detail)
        {
          this.step = step;
          started = Stopwatch.GetTimestamp();
          Write(step, detail is null ? "begin" : $"begin  |  {detail}");
        }

        public void Dispose()
        {
          var elapsed = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
          Write(step, $"end ({elapsed:F1} ms)");
        }
      }

      /// <summary>
      /// Runs one teardown step, traces the outcome, and swallows any failure.
      /// </summary>
      /// <remarks>
      /// Teardown steps have to be independent: one throwing must not skip the ones after
      /// it. Losing RhinoCore.Dispose because an earlier step threw leaves Rhino live in a
      /// process that is already unwinding, which is how a clean exit turns into a crash.
      /// </remarks>
      public static bool Try(string step, Action action)
      {
        try
        {
          action();
          Write(step, "ok");
          return true;
        }
        catch (Exception e)
        {
          Fail(step, e);
          return false;
        }
      }
      #endregion

      #region Late crash handler
      static bool installed;
      static UnhandledExceptionFilter filterDelegate;   // rooted: the OS holds a raw pointer to this
      static IntPtr previousFilter = IntPtr.Zero;
      static int handlingCrash;

      /// <summary>
      /// Installs a last-chance handler covering the window after Revit closes its journal.
      /// </summary>
      /// <remarks>
      /// Two things are hooked. The managed AppDomain events cover an orderly exit. The
      /// native top-level filter covers what the CER dumps actually showed: a raw access
      /// violation in JIT compiled code with no managed handler left to convert it into a
      /// NullReferenceException. The previous filter (Autodesk CER) is chained, so the
      /// Autodesk report still happens exactly as before.
      /// </remarks>
      public static void InstallLateCrashHandler()
      {
        if (!Enabled || installed) return;
        installed = true;

        try
        {
          AppDomain.CurrentDomain.ProcessExit += (s, e) => Write("AppDomain.ProcessExit", "runtime is shutting down");
          AppDomain.CurrentDomain.DomainUnload += (s, e) => Write("AppDomain.DomainUnload", "domain unloading");
          AppDomain.CurrentDomain.UnhandledException += (s, e) =>
          {
            if (e.ExceptionObject is Exception exception) Fail("AppDomain.UnhandledException", exception);
            else Write("AppDomain.UnhandledException", $"non-Exception: {e.ExceptionObject}");

            CaptureDump("unhandled");
          };

          filterDelegate = OnUnhandledNativeException;
          previousFilter = SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(filterDelegate));

          Write("InstallLateCrashHandler", $"installed; chaining to previous filter 0x{previousFilter.ToInt64():X}");
        }
        catch (Exception e)
        {
          Fail("InstallLateCrashHandler", e);
        }
      }

      /// <summary>Marks an exit that got all the way through without faulting.</summary>
      public static void NoteCleanExit() => Write("exit", "CLEAN - shutdown completed without a fault");

      [UnmanagedFunctionPointer(CallingConvention.StdCall)]
      delegate int UnhandledExceptionFilter(IntPtr exceptionPointers);

      const int EXCEPTION_CONTINUE_SEARCH = 0;

      static int OnUnhandledNativeException(IntPtr exceptionPointers)
      {
        // Re-entrancy guard: if we fault inside here, get out of the way immediately.
        if (Interlocked.CompareExchange(ref handlingCrash, 1, 0) != 0)
          return ChainToPrevious(exceptionPointers);

        try
        {
          DescribeException(exceptionPointers);
          CaptureDump("crash", exceptionPointers);
        }
        catch { }

        return ChainToPrevious(exceptionPointers);
      }

      static int ChainToPrevious(IntPtr exceptionPointers)
      {
        try
        {
          if (previousFilter != IntPtr.Zero)
          {
            var previous = Marshal.GetDelegateForFunctionPointer<UnhandledExceptionFilter>(previousFilter);
            return previous(exceptionPointers);
          }
        }
        catch { }

        return EXCEPTION_CONTINUE_SEARCH;
      }

      static void DescribeException(IntPtr exceptionPointers)
      {
        if (exceptionPointers == IntPtr.Zero) { Write("native crash", "no EXCEPTION_POINTERS"); return; }

        // EXCEPTION_POINTERS { PEXCEPTION_RECORD; PCONTEXT; }
        var record = Marshal.ReadIntPtr(exceptionPointers);
        if (record == IntPtr.Zero) { Write("native crash", "no EXCEPTION_RECORD"); return; }

        // EXCEPTION_RECORD { DWORD Code; DWORD Flags; PEXCEPTION_RECORD; PVOID Address; DWORD NumberParameters; DWORD pad; ULONG_PTR Information[15]; }
        var code = unchecked((uint) Marshal.ReadInt32(record, 0));
        var address = Marshal.ReadIntPtr(record, 16);
        var parameterCount = Marshal.ReadInt32(record, 24);

        var detail = new StringBuilder();
        detail.Append($"code 0x{code:X8} ({DescribeCode(code)}) at 0x{address.ToInt64():X16}");

        // For an access violation: [0] = 0 read / 1 write / 8 execute, [1] = the address touched.
        if (code == 0xC0000005 && parameterCount >= 2)
        {
          var operation = Marshal.ReadIntPtr(record, 32).ToInt64();
          var target = Marshal.ReadIntPtr(record, 40).ToInt64();
          var verb = operation == 0 ? "reading" : operation == 1 ? "writing" : operation == 8 ? "executing" : $"op {operation}";
          detail.Append($"; {verb} 0x{target:X16}");
        }

        detail.Append($"; module {ModuleContaining(address)}");

        Write("native crash", detail.ToString());
      }

      static string DescribeCode(uint code)
      {
        switch (code)
        {
          case 0xC0000005: return "ACCESS_VIOLATION";
          case 0xC0000006: return "IN_PAGE_ERROR";
          case 0xC000001D: return "ILLEGAL_INSTRUCTION";
          case 0xC0000025: return "NONCONTINUABLE_EXCEPTION";
          case 0xC00000FD: return "STACK_OVERFLOW";
          case 0xC0000409: return "STACK_BUFFER_OVERRUN";
          case 0xE0434352: return "CLR_EXCEPTION";
          default: return "unknown";
        }
      }

      /// <summary>Names the module holding an address, or says it is dynamic code.</summary>
      /// <remarks>
      /// "no module" is itself the finding: it means JIT compiled managed code or a runtime
      /// stub, which is where both of the captured CER dumps died.
      /// </remarks>
      static string ModuleContaining(IntPtr address)
      {
        try
        {
          var target = address.ToInt64();
          foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
          {
            var start = module.BaseAddress.ToInt64();
            if (target >= start && target < start + module.ModuleMemorySize)
              return $"{Path.GetFileName(module.FileName)}+0x{target - start:X}";
          }

          return "none (JIT compiled managed code or runtime stub)";
        }
        catch { return "unavailable"; }
      }

      /// <summary>
      /// Writes a dump rich enough for SOS, which the Autodesk CER minidump is not.
      /// </summary>
      /// <remarks>
      /// Private read/write memory carries the managed heap, so dotnet-dump analyze can name
      /// the faulting method. Full memory would also pull in every mapped image for little
      /// extra signal and several more GB.
      /// </remarks>
      static void CaptureDump(string reason, IntPtr exceptionPointers = default)
      {
        try
        {
          Directory.CreateDirectory(Folder);

          var path = Path.Combine(Folder, $"rir-{reason}-{CurrentProcessId}-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
          const MiniDumper.MINIDUMP_TYPE type =
            MiniDumper.MINIDUMP_TYPE.MiniDumpWithPrivateReadWriteMemory |
            MiniDumper.MINIDUMP_TYPE.MiniDumpWithDataSegs |
            MiniDumper.MINIDUMP_TYPE.MiniDumpWithHandleData |
            MiniDumper.MINIDUMP_TYPE.MiniDumpWithThreadInfo |
            MiniDumper.MINIDUMP_TYPE.MiniDumpWithUnloadedModules |
            MiniDumper.MINIDUMP_TYPE.MiniDumpWithFullMemoryInfo |
            MiniDumper.MINIDUMP_TYPE.MiniDumpIgnoreInaccessibleMemory;

          Write("CaptureDump", $"writing {path}");

          bool written;
          using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
          {
            if (exceptionPointers == IntPtr.Zero)
            {
              written = MiniDumpWriteDump
              (
                GetCurrentProcess(), CurrentProcessId, stream.SafeFileHandle.DangerousGetHandle(),
                type, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero
              );
            }
            else
            {
              var information = new MINIDUMP_EXCEPTION_INFORMATION
              {
                ThreadId = GetCurrentThreadId(),
                ExceptionPointers = exceptionPointers,
                ClientPointers = false
              };

              var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<MINIDUMP_EXCEPTION_INFORMATION>());
              try
              {
                Marshal.StructureToPtr(information, buffer, false);
                written = MiniDumpWriteDump
                (
                  GetCurrentProcess(), CurrentProcessId, stream.SafeFileHandle.DangerousGetHandle(),
                  type, buffer, IntPtr.Zero, IntPtr.Zero
                );
              }
              finally { Marshal.FreeHGlobal(buffer); }
            }
          }

          Write("CaptureDump", written ? $"wrote {new FileInfo(path).Length / (1024 * 1024)} MB" : $"FAILED (win32 {Marshal.GetLastWin32Error()})");
        }
        catch (Exception e)
        {
          try { Fail("CaptureDump", e); } catch { }
        }
      }
      #endregion

      #region Native
      static uint CurrentProcessId => (uint) Process.GetCurrentProcess().Id;

      [StructLayout(LayoutKind.Sequential, Pack = 4)]
      struct MINIDUMP_EXCEPTION_INFORMATION
      {
        public uint ThreadId;
        public IntPtr ExceptionPointers;
        [MarshalAs(UnmanagedType.Bool)] public bool ClientPointers;
      }

      [SuppressUnmanagedCodeSecurity]
      [DllImport("kernel32.dll")]
      static extern IntPtr SetUnhandledExceptionFilter(IntPtr filter);

      [SuppressUnmanagedCodeSecurity]
      [DllImport("kernel32.dll")]
      static extern uint GetCurrentThreadId();

      [SuppressUnmanagedCodeSecurity]
      [DllImport("kernel32.dll")]
      static extern IntPtr GetCurrentProcess();

      [SuppressUnmanagedCodeSecurity]
      [DllImport("dbghelp.dll", SetLastError = true)]
      [return: MarshalAs(UnmanagedType.Bool)]
      static extern bool MiniDumpWriteDump
      (
        IntPtr hProcess, uint processId, IntPtr hFile,
        MiniDumper.MINIDUMP_TYPE dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam
      );
      #endregion
    }
  }
}
