using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FocusMem;

internal static partial class Program {
	private const           uint                     AllAccess  = 0x1F0FFF;
	private static readonly int                      SelfPid    = Environment.ProcessId;
	private static readonly Dictionary<uint, int>    IdleRounds = new(); // pid -> 空闲轮次
	private static readonly Dictionary<uint, string> ProcNames  = new(); // pid -> 进程名缓存
	private static readonly Lock                     CacheLock  = new();
	private static          int                      _interval  = 1;  // 轮询间隔(秒)
	private static          int                      _maxRounds = 30; // 最大空闲轮次

	// API声明
	[LibraryImport("user32.dll")] private static partial IntPtr GetForegroundWindow();
	[LibraryImport("user32.dll")] private static partial void GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
	[LibraryImport("kernel32.dll")] private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
	[LibraryImport("kernel32.dll")] private static partial void CloseHandle(IntPtr handle);

	[LibraryImport("psapi.dll")]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static partial void EmptyWorkingSet(IntPtr handle);

	private static void Main(string[] args) {
		ParseArgs(args);

		// 启动时清理所有进程
		Task.Run(ClearAll);

		// 定时检测前台窗口
		var timer = new System.Timers.Timer(_interval * 1000);
		timer.Elapsed += OnTick;
		timer.Start();

		// 等待退出信号
		var exit = new ManualResetEvent(false);
		Console.CancelKeyPress += (_, _) => {
			timer.Stop();
			timer.Dispose();
			exit.Set();
		};
		exit.WaitOne();
	}

	/// <summary>解析命令行参数: -i 间隔(秒) -m 最大空闲轮次</summary>
	private static void ParseArgs(string[] args) {
		int? interval = null, maxRounds = null;

		// 解析参数
		for (var i = 0; i < args.Length; i++) {
			switch (args[i]) {
				case "-i" when i + 1 < args.Length && int.TryParse(args[++i], out var j) && j > 0: interval  = j; break;
				case "-m" when i + 1 < args.Length && int.TryParse(args[++i], out var v) && v > 0: maxRounds = v; break;
			}
		}

		// 参数无效
		if (!interval.HasValue || !maxRounds.HasValue) return;
		_interval  = interval.Value;
		_maxRounds = maxRounds.Value;
	}

	/// <summary>定时器回调：处理当前前台窗口</summary>
	private static void OnTick(object? sender, System.Timers.ElapsedEventArgs e) {
		GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
		TrackIdle(pid);
	}

	/// <summary>更新空闲轮次，清理超时进程 </summary>
	private static void TrackIdle(uint activePid) {
		// 激活的进程重置轮次
		IdleRounds[activePid] = 0;

		// 遍历所有记录，累加轮次并清理超时的
		foreach (var pid in IdleRounds.Keys.ToList().Where(pid => pid != activePid)) {
			IdleRounds[pid] += 1;
			if (IdleRounds[pid] <= _maxRounds) continue;
			ClearByName(pid); // 清理该进程及其同名进程
			IdleRounds.Remove(pid);
		}
	}

	/// <summary>清理所有非自身进程</summary>
	private static void ClearAll() {
		var processes = Process.GetProcesses();
		try {
			Parallel.ForEach(processes, p => {
				if (p.Id > 0 && p.Id != SelfPid) ClearProcess((uint)p.Id);
			});
		} finally {
			foreach (var p in processes) p.Dispose();
		}
	}

	/// <summary>清理指定进程及其所有同名进程</summary>
	private static void ClearByName(uint pid) {
		if (pid == 0 || pid == SelfPid) return;

		// 获取进程名
		var name = GetProcName(pid);
		if (string.IsNullOrEmpty(name)) return;

		// 先清理当前进程
		ClearProcess(pid);

		// 异步清理所有同名进程
		Task.Run(() => {
			foreach (var p in Process.GetProcesses()) {
				try {
					if (p.Id > 0 && p.Id != SelfPid && p.Id != pid && string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) ClearProcess((uint)p.Id);
				} finally {
					p.Dispose();
				}
			}
		});
	}

	/// <summary>获取进程名</summary>
	private static string? GetProcName(uint pid) {
		lock (CacheLock) {
			if (ProcNames.TryGetValue(pid, out var name)) return name;

			try {
				using var p = Process.GetProcessById((int)pid);
				name           = p.ProcessName;
				ProcNames[pid] = name;
				return name;
			} catch {
				return null;
			}
		}
	}

	/// <summary>安全清理单个进程的工作集</summary>
	private static void ClearProcess(uint pid) {
		var handle = OpenProcess(AllAccess, false, pid);
		if (handle == IntPtr.Zero) return;

		try {
			EmptyWorkingSet(handle);
		} finally {
			CloseHandle(handle);
		}
	}
}