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
		public int OcrCpuHardCapPercent; // 纯 CPU 下 OCR 独立限额，防止与主模型叠加占满 100%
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

	internal sealed class ProcessGuardReport
	{
		public int RequestedCpuCapPercent;
		public bool CpuRateLimitApplied;
		public bool JobAssigned;
		public bool PriorityApplied;
		public int LastWin32Error;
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

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

		private const int RelationProcessorCore = 0;
		private const int ErrorInsufficientBuffer = 122;

		[DllImport("user32.dll")]
		private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

		private const uint GR_GDIOBJECTS = 0;
		private static int cachedPhysicalCores;

		/// <summary>
		/// 探测本进程真实可用的物理核心数（优先使用 Win32 GetLogicalProcessorInformationEx，
		/// 正确区分 4核4线程 与 4核8线程，结果缓存一次；不可用时回退保守估计）。
		/// </summary>
		public static int DetectPhysicalCoreCount()
		{
			if (cachedPhysicalCores > 0)
			{
				return cachedPhysicalCores;
			}
			int logical = Math.Max(1, Environment.ProcessorCount);
			int detected = ProbePhysicalCoresViaWin32(logical);
			cachedPhysicalCores = Math.Max(1, Math.Min(logical, detected));
			return cachedPhysicalCores;
		}

		private static int ProbePhysicalCoresViaWin32(int logicalFallback)
		{
			try
			{
				ulong processAffinity = 0;
				try
				{
					using (Process p = Process.GetCurrentProcess())
					{
						processAffinity = (ulong)p.ProcessorAffinity.ToInt64();
					}
				}
				catch
				{
					processAffinity = 0;
				}

				uint len = 0;
				GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
				if (len == 0 || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
				{
					return FallbackEstimatePhysicalCores(logicalFallback);
				}

				IntPtr buffer = Marshal.AllocHGlobal((int)len);
				try
				{
					if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref len))
					{
						return FallbackEstimatePhysicalCores(logicalFallback);
					}
					System.Collections.Generic.List<ulong> coreMasks = new System.Collections.Generic.List<ulong>();
					int offset = 0;
					while (offset + 8 <= (int)len)
					{
						int relationship = Marshal.ReadInt32(buffer, offset);
						int size = Marshal.ReadInt32(buffer, offset + 4);
						if (size <= 0 || offset + size > (int)len)
						{
							break;
						}
						if (relationship == RelationProcessorCore && size >= 8 + 24 + IntPtr.Size)
						{
							// PROCESSOR_RELATIONSHIP 偏移：Flags(1) + EfficiencyClass(1) + Reserved(20) + GroupCount(2) = 24 字节后为 GROUP_AFFINITY[0].Mask
							int groupCount = Marshal.ReadInt16(buffer, offset + 8 + 22);
							if (groupCount > 0)
							{
								ulong mask = (IntPtr.Size == 8)
									? (ulong)Marshal.ReadInt64(buffer, offset + 8 + 24)
									: (uint)Marshal.ReadInt32(buffer, offset + 8 + 24);
								if (mask != 0)
								{
									coreMasks.Add(mask);
								}
							}
						}
						offset += size;
					}
					return ComputePhysicalCoresFromCoreMasks(coreMasks.ToArray(), processAffinity, logicalFallback);
				}
				finally
				{
					Marshal.FreeHGlobal(buffer);
				}
			}
			catch
			{
				return FallbackEstimatePhysicalCores(logicalFallback);
			}
		}

		/// <summary>
		/// 纯函数：根据每个物理核心的逻辑处理器位掩码与进程亲和性掩码，计算本进程可用的物理核心数。
		/// </summary>
		internal static int ComputePhysicalCoresFromCoreMasks(ulong[] coreMasks, ulong processAffinity, int logicalFallback)
		{
			int safeLogical = Math.Max(1, logicalFallback);
			if (coreMasks == null || coreMasks.Length == 0)
			{
				return FallbackEstimatePhysicalCores(safeLogical);
			}
			int count = 0;
			for (int i = 0; i < coreMasks.Length; i++)
			{
				ulong mask = coreMasks[i];
				if (mask == 0) continue;
				if (processAffinity == 0 || (mask & processAffinity) != 0)
				{
					count++;
				}
			}
			if (count <= 0)
			{
				return FallbackEstimatePhysicalCores(safeLogical);
			}
			return Math.Max(1, Math.Min(safeLogical, count));
		}

		internal static int FallbackEstimatePhysicalCores(int logical)
		{
			int safe = Math.Max(1, logical);
			if (safe >= 4)
			{
				return Math.Max(2, safe / 2);
			}
			return safe;
		}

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
			int physical = DetectPhysicalCoreCount();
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
					OcrCpuHardCapPercent = 0,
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
					OcrCpuHardCapPercent = 50,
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
					OcrCpuHardCapPercent = 70,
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
				OcrCpuHardCapPercent = 60,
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

		public static ProcessGuardReport ApplyProcessGuard(Process process, ProcessJob job, ComputeProfile profile, bool isOcr)
		{
			ProcessGuardReport report = new ProcessGuardReport();
			if (process == null || profile == null)
			{
				return report;
			}
			int cap = isOcr ? profile.OcrCpuHardCapPercent : profile.CpuHardCapPercent;
			report.RequestedCpuCapPercent = cap;
			try
			{
				if (job != null)
				{
					if (cap > 0)
					{
						report.CpuRateLimitApplied = job.SetCpuRateLimit(cap);
					}
					report.JobAssigned = job.Assign(process);
					report.LastWin32Error = job.LastWin32Error;
				}
			}
			catch
			{
			}
			try
			{
				process.PriorityClass = isOcr ? ProcessPriorityClass.BelowNormal : profile.ComputePriority;
				report.PriorityApplied = true;
			}
			catch
			{
			}
			return report;
		}
	}
}
