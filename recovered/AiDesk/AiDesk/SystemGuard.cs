using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AiDesk
{
	internal enum HardwareTier
	{
		GpuFull,
		CpuHighCore,
		CpuBalanced,
		CpuUltraSafe
	}

	internal sealed class ComputeProfile
	{
		public HardwareTier Tier;
		public string TierLabel;
		public bool IsGpu;
		public int LogicalCores;
		public int PhysicalCores;
		public long TotalMemoryMb;
		public long AvailableMemoryMb;
		public int DecodeThreads;
		public int BatchThreads;
		public int CpuHardCapPercent; // 0 表示不限制（独显模式）
		public int BatchSize;
		public int UbatchSize;
		public int MaxContextSize;
		public bool AllowDraftModel;
		public int OcrThreads;
		public int OcrIdleReleaseSeconds; // 0 表示常驻，>0 表示空闲 N 秒后自动退出回收内存
		public bool SkipStartupOcrPrewarm;
		public int StreamIntervalMs;
		public ProcessPriorityClass ComputePriority;
	}

	/// <summary>
	/// 硬件自适应与防卡死内核守护器：
	/// 1. 探测真实物理内存与 CPU 核数，自动分四档调优；
	/// 2. 结合 Win32 Job Object 硬性 CPU 封顶与优先级倒挂，确保低配纯 CPU 电脑满载推理时鼠标、键盘与“停止”按钮永远丝滑响应；
	/// 3. 控制 OCR OpenMP 线程数与低内存空闲自动回收，杜绝 8GB 老机虚拟内存雪崩。
	/// </summary>
	internal static class SystemGuard
	{
		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
		private struct MEMORYSTATUSEX
		{
			public uint dwLength;
			public uint dwMemoryLoad;
			public ulong ullTotalPhys;
			public ulong ullAvailPhys;
			public ulong ullTotalPageFile;
			public ulong ullAvailPageFile;
			public ulong ullTotalVirtual;
			public ulong ullAvailVirtual;
			public ulong ullAvailExtendedVirtual;
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

		[DllImport("user32.dll")]
		private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

		private const uint GR_GDIOBJECTS = 0;

		public static int GetCurrentProcessGdiHandleCount()
		{
			try
			{
				using (Process p = Process.GetCurrentProcess())
				{
					return (int)GetGuiResources(p.Handle, GR_GDIOBJECTS);
				}
			}
			catch
			{
				return -1;
			}
		}

		public static void ProbeMemoryMb(out long totalMb, out long availMb)
		{
			totalMb = 8192;
			availMb = 4096;
			try
			{
				MEMORYSTATUSEX mem = new MEMORYSTATUSEX();
				mem.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
				if (GlobalMemoryStatusEx(ref mem))
				{
					totalMb = (long)(mem.ullTotalPhys / (1024UL * 1024UL));
					availMb = (long)(mem.ullAvailPhys / (1024UL * 1024UL));
				}
			}
			catch
			{
			}
		}

		public static ComputeProfile DetectCurrentProfile(bool isGpu)
		{
			int logical = Math.Max(1, Environment.ProcessorCount);
			int physical = LlamaService.DetectPhysicalCoreCount();
			long totalMb;
			long availMb;
			ProbeMemoryMb(out totalMb, out availMb);
			return DecideProfile(logical, physical, totalMb, availMb, isGpu);
		}

		internal static ComputeProfile DecideProfile(int logicalCores, int physicalCores, long totalMemMb, long availMemMb, bool isGpu)
		{
			int logical = Math.Max(1, logicalCores);
			int physical = Math.Max(1, Math.Min(logical, physicalCores));

			if (isGpu)
			{
				return new ComputeProfile
				{
					Tier = HardwareTier.GpuFull,
					TierLabel = "独显全速",
					IsGpu = true,
					LogicalCores = logical,
					PhysicalCores = physical,
					TotalMemoryMb = totalMemMb,
					AvailableMemoryMb = availMemMb,
					DecodeThreads = Math.Max(2, Math.Min(4, logical)),
					BatchThreads = Math.Max(2, Math.Min(4, logical)),
					CpuHardCapPercent = 0,
					BatchSize = 2048,
					UbatchSize = 512,
					MaxContextSize = 16384,
					AllowDraftModel = false,
					OcrThreads = Math.Max(2, Math.Min(6, physical)),
					OcrIdleReleaseSeconds = 0,
					SkipStartupOcrPrewarm = false,
					StreamIntervalMs = 50,
					ComputePriority = ProcessPriorityClass.Normal
				};
			}

			// 极低配纯 CPU 档：<=4 逻辑核 或 当前空闲内存 < 2.5GB 或总内存 <= 6GB
			if (logical <= 4 || availMemMb < 2560 || (totalMemMb > 0 && totalMemMb <= 6144))
			{
				int safeBatch = Math.Max(1, Math.Min(3, logical - 1));
				if (logical >= 4) safeBatch = 3;
				return new ComputeProfile
				{
					Tier = HardwareTier.CpuUltraSafe,
					TierLabel = "CPU 极稳防卡死",
					IsGpu = false,
					LogicalCores = logical,
					PhysicalCores = physical,
					TotalMemoryMb = totalMemMb,
					AvailableMemoryMb = availMemMb,
					DecodeThreads = Math.Max(1, Math.Min(2, physical)),
					BatchThreads = safeBatch,
					CpuHardCapPercent = 80,
					BatchSize = 256,
					UbatchSize = 128,
					MaxContextSize = 3072,
					AllowDraftModel = false,
					OcrThreads = Math.Max(1, Math.Min(2, physical - 1)),
					OcrIdleReleaseSeconds = 60,
					SkipStartupOcrPrewarm = true,
					StreamIntervalMs = 150,
					ComputePriority = ProcessPriorityClass.BelowNormal
				};
			}

			// 高配多核纯 CPU 档：>=12 逻辑核 且空闲内存 >= 4GB
			if (logical >= 12 && availMemMb >= 4096)
			{
				return new ComputeProfile
				{
					Tier = HardwareTier.CpuHighCore,
					TierLabel = "CPU 多核疾速",
					IsGpu = false,
					LogicalCores = logical,
					PhysicalCores = physical,
					TotalMemoryMb = totalMemMb,
					AvailableMemoryMb = availMemMb,
					DecodeThreads = Math.Max(2, Math.Min(8, physical)),
					BatchThreads = Math.Max(4, logical - 2),
					CpuHardCapPercent = 90,
					BatchSize = 512,
					UbatchSize = 512,
					MaxContextSize = 6144,
					AllowDraftModel = true,
					OcrThreads = Math.Max(2, Math.Min(6, physical / 2)),
					OcrIdleReleaseSeconds = 0,
					SkipStartupOcrPrewarm = false,
					StreamIntervalMs = 80,
					ComputePriority = ProcessPriorityClass.Normal
				};
			}

			// 标准中配纯 CPU 档（6~10 逻辑核 或 8GB/16GB 常规笔记本）
			return new ComputeProfile
			{
				Tier = HardwareTier.CpuBalanced,
				TierLabel = "CPU 均衡防卡",
				IsGpu = false,
				LogicalCores = logical,
				PhysicalCores = physical,
				TotalMemoryMb = totalMemMb,
				AvailableMemoryMb = availMemMb,
				DecodeThreads = Math.Max(2, Math.Min(6, physical)),
				BatchThreads = Math.Max(2, logical - 2),
				CpuHardCapPercent = 85,
				BatchSize = 512,
				UbatchSize = 256,
				MaxContextSize = 6144,
				AllowDraftModel = availMemMb >= 3072,
				OcrThreads = Math.Max(1, Math.Min(4, physical - 1)),
				OcrIdleReleaseSeconds = availMemMb < 3200 ? 90 : 0,
				SkipStartupOcrPrewarm = availMemMb < 3200,
				StreamIntervalMs = 120,
				ComputePriority = ProcessPriorityClass.BelowNormal
			};
		}

		public static void ApplyProcessGuard(Process process, ProcessJob job, ComputeProfile profile, bool isOcr)
		{
			if (process == null || profile == null)
			{
				return;
			}
			try
			{
				if (job != null)
				{
					if (profile.CpuHardCapPercent > 0)
					{
						job.SetCpuRateLimit(profile.CpuHardCapPercent);
					}
					job.Assign(process);
				}
			}
			catch
			{
			}
			try
			{
				process.PriorityClass = isOcr ? ProcessPriorityClass.BelowNormal : profile.ComputePriority;
			}
			catch
			{
			}
		}
	}
}
