using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DumbTrader.Services;

internal static class WorkerNative
{
    private const uint StartupStdHandles = 0x100;
    private const uint SuspendedHiddenUnicode = 0x08080404;
    private const uint Limits = 0x0000210A; // Kill on close, process memory, one active process, per-process CPU.
    private const uint TokenQuery = 0x0008;
    private const int TokenIsAppContainer = 29;
    private const int TokenAppContainerSid = 31;
    private static readonly UIntPtr HandleList = new(0x00020002U);
    private static readonly UIntPtr SecurityCapabilities = new(0x00020009U);

    internal sealed class Profile : IDisposable
    {
        internal string Name { get; } = "DumbTrader.Strategy." + Guid.NewGuid().ToString("N");
        internal IntPtr Sid { get; }

        internal Profile()
        {
            Marshal.ThrowExceptionForHR(CreateAppContainerProfile(Name, Name, "DumbTrader isolated strategy", IntPtr.Zero, 0, out var sid));
            Sid = sid;
        }

        public void Dispose()
        {
            if (Sid == IntPtr.Zero) return;
            FreeSid(Sid);
            _ = DeleteAppContainerProfile(Name);
        }
    }

    internal static (SafeFileHandle Read, SafeFileHandle Write) Pipe(bool inheritedRead)
    {
        var attributes = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = 1
        };
        Verify(CreatePipe(out var read, out var write, ref attributes, 0), "파이프 생성");
        try
        {
            Verify(SetHandleInformation(inheritedRead ? write : read, 1, 0), "파이프 상속 제한");
            return (read, write);
        }
        catch
        {
            read.Dispose();
            write.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle Launch(string executable, string folder, IntPtr appContainerSid,
        SafeFileHandle input, SafeFileHandle output)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); Failure("전략 Job Object 생성"); }
        try
        {
            var limits = new ExtendedLimits
            {
                Basic = new() { Flags = Limits, ActiveProcessLimit = 1, ProcessTime = TimeSpan.FromSeconds(25).Ticks },
                ProcessMemory = new UIntPtr(384U * 1024 * 1024)
            };
            Verify(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()), "전략 프로세스 한도 설정");
            using var attributes = new ProcessAttributes(appContainerSid, input, output);
            var start = new StartupInfoEx
            {
                Info = new() { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = StartupStdHandles,
                    StdInput = input.DangerousGetHandle(), StdOutput = output.DangerousGetHandle(), StdError = output.DangerousGetHandle() },
                Attributes = attributes.Pointer
            };
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            // CreateProcess uses LOCALAPPDATA to locate the profile and substitutes its AppContainer folder.
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var environment = $"DOTNET_EnableDiagnostics=0\0LOCALAPPDATA={local}\0SystemRoot={windows}\0TEMP={folder}\0TMP={folder}\0WINDIR={windows}\0\0";
            var nativeEnvironment = Marshal.StringToHGlobalUni(environment);
            try
            {
                Verify(CreateProcessW(executable, new StringBuilder($"\"{executable}\""), IntPtr.Zero, IntPtr.Zero, true,
                    SuspendedHiddenUnicode, nativeEnvironment, folder, ref start, out var child), "AppContainer 시작");
                using var process = new SafeFileHandle(child.Process, ownsHandle: true);
                using var thread = new SafeFileHandle(child.Thread, ownsHandle: true);
                try
                {
                    Verify(AssignProcessToJobObject(job, process), "전략 Job Object 할당");
                    VerifyToken(process, appContainerSid);
                    if (ResumeThread(thread) == uint.MaxValue) Failure("전략 워커 실행");
                    return job;
                }
                catch
                {
                    _ = TerminateProcess(process, 1);
                    throw;
                }
            }
            finally { Marshal.FreeHGlobal(nativeEnvironment); }
        }
        catch { job.Dispose(); throw; }
    }

    private static void VerifyToken(SafeFileHandle process, IntPtr sid)
    {
        Verify(OpenProcessToken(process, TokenQuery, out var token), "전략 토큰 조회");
        using (token)
        {
            var value = Marshal.AllocHGlobal(256);
            try
            {
                Verify(GetTokenInformation(token, TokenIsAppContainer, value, 256, out _), "AppContainer 토큰 검증");
                if (Marshal.ReadInt32(value) != 1)
                    throw new InvalidOperationException("제한된 AppContainer 토큰이 적용되지 않았습니다.");
                Verify(GetTokenInformation(token, TokenAppContainerSid, value, 256, out _), "AppContainer SID 조회");
                if (!EqualSid(Marshal.ReadIntPtr(value), sid))
                    throw new InvalidOperationException("전략 워커의 AppContainer SID가 일치하지 않습니다.");
            }
            finally { Marshal.FreeHGlobal(value); }
        }
    }

    private sealed class ProcessAttributes : IDisposable
    {
        internal IntPtr Pointer { get; }
        private readonly IntPtr _caps;
        private readonly IntPtr _handles;
        private bool _initialized;

        internal ProcessAttributes(IntPtr sid, SafeFileHandle input, SafeFileHandle output)
        {
            nuint length = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref length);
            if (length == 0) Failure("전략 프로세스 속성 크기");
            Pointer = Marshal.AllocHGlobal(checked((int)length));
            _caps = Marshal.AllocHGlobal(Marshal.SizeOf<Capabilities>());
            _handles = Marshal.AllocHGlobal(IntPtr.Size * 2);
            try
            {
                Verify(InitializeProcThreadAttributeList(Pointer, 2, 0, ref length), "전략 프로세스 속성 초기화");
                _initialized = true;
                Marshal.StructureToPtr(new Capabilities { Sid = sid }, _caps, false);
                Marshal.WriteIntPtr(_handles, input.DangerousGetHandle());
                Marshal.WriteIntPtr(_handles, IntPtr.Size, output.DangerousGetHandle());
                Verify(UpdateProcThreadAttribute(Pointer, 0, SecurityCapabilities, _caps,
                    (nuint)Marshal.SizeOf<Capabilities>(), IntPtr.Zero, IntPtr.Zero), "전략 AppContainer 권한 적용");
                Verify(UpdateProcThreadAttribute(Pointer, 0, HandleList, _handles,
                    (nuint)(IntPtr.Size * 2), IntPtr.Zero, IntPtr.Zero), "전략 파이프 핸들 적용");
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (_initialized) DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer);
            Marshal.FreeHGlobal(_caps);
            Marshal.FreeHGlobal(_handles);
        }
    }

    private static void Verify(bool passed, string action) { if (!passed) Failure(action); }
    private static void Failure(string action)
    {
        var code = Marshal.GetLastWin32Error();
        throw new Win32Exception(code, $"{action} 실패 (Win32 {code})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int InheritHandle; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities { public IntPtr Sid, List; public uint Count, Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Info; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public IntPtr ReservedData, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string title, string description, IntPtr capabilities, uint count, out IntPtr sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32.dll")] private static extern IntPtr FreeSid(IntPtr sid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool EqualSid(IntPtr first, IntPtr second);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeFileHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeFileHandle token, int type, IntPtr value, int length, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributes, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributes, uint flags, UIntPtr attribute, IntPtr value,
        nuint size, IntPtr previousValue, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx start, out ProcessInfo child);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(SafeFileHandle process, uint exit);
}
