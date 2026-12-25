using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AiDesk
{
	internal sealed class ProcessJob : IDisposable
	{
		private const int JobObjectExtendedLimitInformation = 9;
		private const int JobObjectCpuRateControlInformation = 15;
		private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
		private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x00000001;
		private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x00000004;

		[StructLayout(LayoutKind.Sequential)]
		private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
		{
			public uint ControlFlags;
			public uint CpuRate;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
		{
			public long PerProcessUserTimeLimit;
			public long PerJobUserTimeLimit;
			public uint LimitFlags;
			public UIntPtr MinimumWorkingSetSize;
			public UIntPtr MaximumWorkingSetSize;
			public uint ActiveProcessLimit;
			public UIntPtr Affinity;
			public uint PriorityClass;
			public uint SchedulingClass;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct IO_COUNTERS
		{
			public ulong ReadOperationCount;
			public ulong WriteOperationCount;
			public ulong OtherOperationCount;
			public ulong ReadTransferCount;
			public ulong WriteTransferCount;
			public ulong OtherTransferCount;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
		{
			public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
			public IO_COUNTERS IoInfo;
			public UIntPtr ProcessMemoryLimit;
			public UIntPtr JobMemoryLimit;
			public UIntPtr PeakProcessMemoryUsed;
			public UIntPtr PeakJobMemoryUsed;
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
		private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool CloseHandle(IntPtr hObject);

		private IntPtr handle;

		public bool LastCpuRateLimitApplied { get; private set; }
		public int LastCpuRateLimitPercent { get; private set; }
		public bool LastAssignSucceeded { get; private set; }
		public int LastWin32Error { get; private set; }

		public ProcessJob()
		{
			handle = CreateJobObject(IntPtr.Zero, null);
			if (handle == IntPtr.Zero)
			{
				return;
			}
			JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
			info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
			int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
			IntPtr ptr = Marshal.AllocHGlobal(length);
			try
			{
				Marshal.StructureToPtr(info, ptr, false);
				SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ptr, (uint)length);
			}
			finally
			{
				Marshal.FreeHGlobal(ptr);
			}
		}

		/// <summary>
		/// 通过 Windows 内核 Job Object 硬性封顶子进程最高 CPU 占用率（1..100），物理保留算力给桌面与鼠标，杜绝低配机卡死。
		/// </summary>
		public bool SetCpuRateLimit(int maxPercent)
		{
			LastCpuRateLimitApplied = false;
			LastCpuRateLimitPercent = maxPercent;
			if (handle == IntPtr.Zero || maxPercent <= 0 || maxPercent >= 100)
			{
				return false;
			}
			try
			{
				JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
				{
					ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
					CpuRate = (uint)(Math.Max(10, Math.Min(99, maxPercent)) * 100)
				};
				int length = Marshal.SizeOf(typeof(JOBOBJECT_CPU_RATE_CONTROL_INFORMATION));
				IntPtr ptr = Marshal.AllocHGlobal(length);
				try
				{
					Marshal.StructureToPtr(info, ptr, false);
					bool ok = SetInformationJobObject(handle, JobObjectCpuRateControlInformation, ptr, (uint)length);
					LastCpuRateLimitApplied = ok;
					LastWin32Error = ok ? 0 : Marshal.GetLastWin32Error();
					return ok;
				}
				finally
				{
					Marshal.FreeHGlobal(ptr);
				}
			}
			catch
			{
				LastCpuRateLimitApplied = false;
				return false;
			}
		}

		public bool Assign(Process process)
		{
			LastAssignSucceeded = false;
			if (handle == IntPtr.Zero || process == null)
			{
				return false;
			}
			try
			{
				bool ok = AssignProcessToJobObject(handle, process.Handle);
				LastAssignSucceeded = ok;
				LastWin32Error = ok ? 0 : Marshal.GetLastWin32Error();
				return ok;
			}
			catch
			{
				LastAssignSucceeded = false;
				return false;
			}
		}

		public void Dispose()
		{
			if (handle != IntPtr.Zero)
			{
				CloseHandle(handle);
				handle = IntPtr.Zero;
			}
		}
	}
}
