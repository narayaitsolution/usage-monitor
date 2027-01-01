using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace UsageMonitor
{
    sealed class CliJob : IDisposable
    {
        const uint StartSuspended = 4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;
        const uint UseStandardHandles = 0x100, KillOnClose = 0x2000;
        const int JobAccounting = 1, JobExtendedLimits = 9, HandleList = 0x20002;
        readonly SafeFileHandle job;
        readonly SafeFileHandle process;
        public readonly StreamWriter Input;
        public readonly StreamReader Output;
        public readonly StreamReader Error;

        public CliJob(string application, string command, string directory, string environment, bool mergeError)
        {
            job = CreateJobObject(IntPtr.Zero, null);
            try
            {
                Check(!job.IsInvalid);
                var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnClose } };
                Check(SetInformationJobObject(job, JobExtendedLimits, ref limits, Marshal.SizeOf(typeof(ExtendedLimits))));
                using (var input = new Pipe(true))
                using (var output = new Pipe(false))
                using (var error = mergeError ? null : new Pipe(false))
                {
                    process = Launch(application, command, directory, environment, input.Child, output.Child,
                        mergeError ? output.Child : error.Child);
                    var utf8 = new UTF8Encoding(false);
                    Input = new StreamWriter(input.Open(), utf8) { AutoFlush = true, NewLine = "\n" };
                    Output = new StreamReader(output.Open(), utf8);
                    if (error != null) Error = new StreamReader(error.Open(), utf8);
                }
            }
            catch
            {
                job.Dispose();
                CloseStreams();
                if (process != null) process.Dispose();
                throw;
            }
        }

        SafeFileHandle Launch(string application, string command, string directory, string environment,
            SafeFileHandle input, SafeFileHandle output, SafeFileHandle error)
        {
            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            Check(size != IntPtr.Zero);
            IntPtr attributes = Marshal.AllocHGlobal(size);
            try
            {
                Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
                try { return LaunchWithHandles(application, command, directory, environment, input, output, error, attributes); }
                finally { DeleteProcThreadAttributeList(attributes); }
            }
            finally { Marshal.FreeHGlobal(attributes); }
        }

        SafeFileHandle LaunchWithHandles(string application, string command, string directory, string environment,
            SafeFileHandle input, SafeFileHandle output, SafeFileHandle error, IntPtr attributes)
        {
            int count = output == error ? 2 : 3;
            IntPtr handles = Marshal.AllocHGlobal(count * IntPtr.Size);
            IntPtr variables = IntPtr.Zero;
            try
            {
                Marshal.WriteIntPtr(handles, input.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size, output.DangerousGetHandle());
                if (count == 3) Marshal.WriteIntPtr(handles, 2 * IntPtr.Size, error.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(attributes, 0, new IntPtr(HandleList), handles,
                    new IntPtr(count * IntPtr.Size), IntPtr.Zero, IntPtr.Zero));
                variables = Marshal.StringToHGlobalUni(environment);
                var startup = new StartupEx
                {
                    Attributes = attributes,
                    Startup = new Startup
                    {
                        Size = Marshal.SizeOf(typeof(StartupEx)), Flags = UseStandardHandles,
                        Input = input.DangerousGetHandle(), Output = output.DangerousGetHandle(), Error = error.DangerousGetHandle()
                    }
                };
                return StartSuspendedInJob(application, command, directory, variables, ref startup);
            }
            finally
            {
                Marshal.FreeHGlobal(variables);
                Marshal.FreeHGlobal(handles);
            }
        }

        SafeFileHandle StartSuspendedInJob(string application, string command, string directory, IntPtr variables, ref StartupEx startup)
        {
            ProcessInfo info;
            Check(CreateProcess(application, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, true,
                StartSuspended | UnicodeEnvironment | ExtendedStartup | NoWindow, variables, directory, ref startup, out info));
            using (var thread = new SafeFileHandle(info.Thread, true))
            {
                var launched = new SafeFileHandle(info.Process, true);
                try
                {
                    Check(AssignProcessToJobObject(job, launched));
                    Check(ResumeThread(thread) != uint.MaxValue);
                    return launched;
                }
                catch
                {
                    TerminateProcess(launched, 1);
                    launched.Dispose();
                    throw;
                }
            }
        }

        const uint GraceMs = 3000;

        public int Wait()
        {
            Check(WaitForSingleObject(process, uint.MaxValue) == 0);
            int code;
            Check(GetExitCodeProcess(process, out code));
            return code;
        }

        public void Stop()
        {
            Check(TerminateJobObject(job, 1));
        }

        /// End of input asks the CLI to exit by itself: killing it during a token refresh could lose the new token.
        public void StopGracefully()
        {
            try { Input.Dispose(); }
            catch (IOException) { } // the CLI already closed its end
            WaitForSingleObject(process, GraceMs);
            Stop();
        }

        public void Dispose()
        {
            try
            {
                Stop();
                Wait();
                var deadline = Stopwatch.StartNew();
                Accounting counts;
                do
                {
                    Check(QueryInformationJobObject(job, JobAccounting, out counts, Marshal.SizeOf(typeof(Accounting)), IntPtr.Zero));
                    if (counts.Active == 0) return;
                    Thread.Sleep(10);
                } while (deadline.ElapsedMilliseconds < 2500);
                throw new IOException("cli child processes did not exit");
            }
            finally
            {
                job.Dispose();
                process.Dispose();
                CloseStreams();
            }
        }

        void CloseStreams()
        {
            if (Output != null) Output.Dispose();
            if (Error != null) Error.Dispose();
            if (Input != null) Input.Dispose();
        }

        static void Check(bool success)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        sealed class Pipe : IDisposable
        {
            SafeFileHandle parent;
            readonly FileAccess access;
            public readonly SafeFileHandle Child;

            public Pipe(bool input)
            {
                SafeFileHandle read, write;
                var security = new Security { Size = Marshal.SizeOf(typeof(Security)), Inherit = 1 };
                Check(CreatePipe(out read, out write, ref security, 0));
                parent = input ? write : read;
                Child = input ? read : write;
                access = input ? FileAccess.Write : FileAccess.Read;
                if (SetHandleInformation(parent, 1, 0)) return;
                int error = Marshal.GetLastWin32Error();
                Dispose();
                throw new Win32Exception(error);
            }

            public Stream Open()
            {
                var stream = new FileStream(parent, access, 4096, false);
                parent = null;
                return stream;
            }

            public void Dispose()
            {
                if (parent != null) parent.Dispose();
                Child.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Security { public int Size; public IntPtr Descriptor; public int Inherit; }
        [StructLayout(LayoutKind.Sequential)]
        struct Startup
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
            public ushort Show, ReservedSize;
            public IntPtr ReservedData, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct StartupEx { public Startup Startup; public IntPtr Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)]
        struct BasicLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinWorkingSet, MaxWorkingSet;
            public uint ProcessLimit;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct ExtendedLimits
        {
            public BasicLimits Basic;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Accounting
        {
            public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
            public uint PageFaults, Total, Active, Terminated;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits data, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting data, int size, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateJobObject(SafeFileHandle job, uint code);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool TerminateProcess(SafeFileHandle process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint ResumeThread(SafeFileHandle thread);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeProcess(SafeFileHandle process, out int code);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref Security security, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value,
            IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")]
        static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
            bool inherit, uint flags, IntPtr environment, string directory, ref StartupEx startup, out ProcessInfo info);
    }
}
