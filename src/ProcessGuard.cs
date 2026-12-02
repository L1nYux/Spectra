using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace L1nyux {
public static class ProcessGuard {
    const int ExtendedLimitInformation = 9;
    const uint KillOnJobClose = 0x2000;
    const uint Utf8CodePage = 65001;
    static readonly Lazy<SafeFileHandle> job = new Lazy<SafeFileHandle>(Create);
    static readonly object consoleGate = new object();

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits {
        public long PerProcessUserTimeLimit,PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize,MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass,SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters {
        public ulong ReadOperationCount,WriteOperationCount,OtherOperationCount;
        public ulong ReadTransferCount,WriteTransferCount,OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits {
        public BasicLimits BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit,JobMemoryLimit,PeakProcessMemoryUsed,PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes,string name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle handle,int infoClass,ref ExtendedLimits limits,uint length);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle handle,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern uint GetConsoleCP();
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetConsoleCP(uint wCodePageID);

    static SafeFileHandle Create() {
        var handle=CreateJobObject(IntPtr.Zero,null);
        if(handle.IsInvalid) {
            int error=Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error,"无法创建 Harness 进程托管对象。");
        }
        var limits=new ExtendedLimits();
        limits.BasicLimitInformation.LimitFlags=KillOnJobClose;
        if(SetInformationJobObject(handle,ExtendedLimitInformation,ref limits,(uint)Marshal.SizeOf(typeof(ExtendedLimits))))
            return handle;
        int code=Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(code,"无法启用 Harness 子进程退出清理。");
    }

    public static void Attach(Process process) {
        if(process==null) throw new ArgumentNullException("process");
        if(!AssignProcessToJobObject(job.Value,process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"无法将子进程加入 Harness 进程托管对象。");
    }
    internal static SafeFileHandle AttachScoped(Process process) {
        var scoped=Create();
        if(AssignProcessToJobObject(scoped,process.Handle))return scoped;
        int error=Marshal.GetLastWin32Error();scoped.Dispose();
        if(process.HasExited)return null;
        throw new Win32Exception(error,"无法为命令和它的子进程建立托管对象。");
    }

    internal static void Start(Process process) {
        if(process==null) throw new ArgumentNullException("process");
        bool started;
        if(process.StartInfo.RedirectStandardInput) {
            // .NET Framework 4.8 initializes StandardInput with Encoding.GetEncoding(GetConsoleCP())
            // and sets AutoFlush=true, which immediately injects a 3-byte UTF-8 BOM under CP 65001.
            lock(consoleGate) {
                uint previousCp=GetConsoleCP();
                bool switched=previousCp==Utf8CodePage && SetConsoleCP(437);
                try { started=process.Start(); }
                finally { if(switched) SetConsoleCP(previousCp); }
            }
        } else {
            started=process.Start();
        }
        if(!started) throw new InvalidOperationException("无法启动 Harness 子进程。");
        try { Attach(process); }
        catch {
            try { if(!process.HasExited) {process.Kill();process.WaitForExit(3000);} }
            catch(InvalidOperationException) {}
            catch(Win32Exception) {}
            throw;
        }
    }
}
}
