using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AclSetup
{
	internal sealed class ExistingInstallation
	{
		public ExistingInstallation(string directory, string version, bool canInstall)
		{
			Directory = directory;
			Version = version;
			CanInstall = canInstall;
		}

		public string Directory { get; private set; }
		public string Version { get; private set; }
		public bool CanInstall { get; private set; }
	}

	internal enum InstallPhase
	{
		Preparing,
		Installing,
		Verifying
	}

	internal sealed partial class InstallerBackend
	{
		public static readonly string TargetVersion = ReadTargetVersion();

		private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ACL";
		private const string ProductKey = @"Software\anjiu\ACL";
		private const string AppFileName = "ACL.exe";
		private const string UninstallerFileName = "uninstall.exe";
		private const string AppDataDirectoryName = "ACLData";
		private const string PayloadResource = "AclSetup.Payload";
		private const string PayloadHashResource = "AclSetup.PayloadSha256";
		private const string AppHashResource = "AclSetup.AppSha256";

		public string DefaultDirectory
		{
			get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ACL"); }
		}

		public ExistingInstallation FindInstallation()
		{
			return FindInstallation(false);
		}

		private ExistingInstallation FindInstallation(bool allowVersionMismatch)
		{
			var pending = Path.Combine(RelocationHome, "pending.txt");
			if (File.Exists(pending))
				throw new InvalidOperationException("检测到上次安装目录迁移未完成。请根据恢复记录检查安装后重试：" + pending);
			return ReadCurrentInstallation(allowVersionMismatch);
		}

		private ExistingInstallation ReadCurrentInstallation(bool allowVersionMismatch = false)
		{
			if (!Environment.Is64BitOperatingSystem)
				throw new InvalidOperationException("此安装包需要 64 位 Windows。");

			if (HasRegistration(RegistryHive.LocalMachine, RegistryView.Registry64)
				|| HasRegistration(RegistryHive.LocalMachine, RegistryView.Registry32)
				|| File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "ACL.lnk")))
				throw new InvalidOperationException("检测到为所有用户安装的 ACL。请使用原安装程序维护该版本。");

			var current = ReadInstallation(RegistryView.Registry64);
			var legacy = ReadInstallation(RegistryView.Registry32);
			if (legacy != null && (current == null || !SamePath(current.Directory, legacy.Directory)
				|| (!allowVersionMismatch && !SameInstallation(current, legacy))))
				throw BadRegistration();
			return current;
		}

		public string ValidateDirectory(string directory, ExistingInstallation install)
		{
			var normalized = NormalizeDirectory(directory);
			if (install != null && !install.CanInstall)
				throw new InvalidOperationException("当前 ACL 版本较新。请使用对应版本的安装包。");
			EnsureDirectoryChain(normalized);
			bool existingDirectory = install != null && SamePath(normalized, install.Directory);
			if (!existingDirectory && PathsOverlap(normalized, RelocationHome))
				throw new InvalidOperationException("请选择迁移备份目录之外的安装位置。");
			if (install != null && !existingDirectory)
			{
				EnsureDirectoryChain(install.Directory);
				if (PathsOverlap(normalized, install.Directory))
					throw new InvalidOperationException("新旧目录不能互相包含。");
				if (PathsOverlap(install.Directory, RelocationHome))
					throw new InvalidOperationException("原安装位置与迁移备份目录重叠。请使用原安装程序维护。");
				EnsureNoLocalAppDataForRelocation(install.Directory);
			}
			if (!existingDirectory)
				RequireEmptyDirectory(normalized, allowLocalAppData: install == null);

			CheckInstallFile(Path.Combine(normalized, AppFileName), false);
			CheckInstallFile(Path.Combine(normalized, UninstallerFileName), false);
			return normalized;
		}

		private static bool PathsOverlap(string first, string second)
		{
			return SamePath(first, second)
				|| first.StartsWith(second + "\\", StringComparison.OrdinalIgnoreCase)
				|| second.StartsWith(first + "\\", StringComparison.OrdinalIgnoreCase);
		}

		private static void RequireEmptyDirectory(string directory, bool allowLocalAppData = false)
		{
			if (!Directory.Exists(directory))
				return;
			var data = Path.Combine(directory, AppDataDirectoryName);
			foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
			{
				if (!allowLocalAppData || !SamePath(data, entry)
					|| (File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
						!= FileAttributes.Directory)
					throw new InvalidOperationException("请选择空目录或新目录，以免覆盖已有文件。");
			}
		}

		internal static void EnsureNoLocalAppDataForRelocation(string directory)
		{
			var data = Path.Combine(directory, AppDataDirectoryName);
			var attributes = ReadAttributes(data);
			if (!attributes.HasValue)
				return;
			if ((attributes.Value & FileAttributes.ReparsePoint) != 0
				|| (attributes.Value & FileAttributes.Directory) == 0
				|| Directory.EnumerateFileSystemEntries(data).Any())
				throw new InvalidOperationException("当前 ACL 安装目录包含本地 ACLData。请选择原目录修复或更新，以保留实例与设置。");
		}

		public Task InstallAsync(string directory, bool desktopShortcut, IProgress<InstallPhase> progress)
		{
			return Task.Run(() =>
			{
				using (var identity = WindowsIdentity.GetCurrent())
				using (var mutex = new Mutex(false, @"Global\com.anjiu.acl.Setup." + identity.User.Value))
				{
					bool acquired;
					try { acquired = mutex.WaitOne(0); }
					catch (AbandonedMutexException) { acquired = true; }
					if (!acquired)
						throw new InvalidOperationException("另一个 ACL 安装程序正在运行。");

					try { Install(directory, desktopShortcut, progress, identity.User); }
					finally { mutex.ReleaseMutex(); }
				}
			});
		}

		public void Launch(string directory)
		{
			var normalized = NormalizeDirectory(directory);
			EnsureDirectoryChain(normalized);
			var install = FindInstallation();
			if (install == null || !SamePath(normalized, install.Directory) || install.Version != TargetVersion)
				throw new InvalidOperationException("无法确认此安装包对应的 ACL 安装。");

			var executable = Path.Combine(normalized, AppFileName);
			CheckInstallFile(executable, true);
			using (var file = File.OpenRead(executable))
			{
				VerifyHash(file, ReadHash(AppHashResource), "ACL 主程序校验失败。");
				using (var process = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = normalized }))
				{
					if (process == null)
						throw new InvalidOperationException("无法启动 ACL。");
				}
			}
		}

		private void Install(string directory, bool desktopShortcut, IProgress<InstallPhase> progress, SecurityIdentifier user)
		{
			if (progress != null) progress.Report(InstallPhase.Preparing);
			var existing = FindInstallation();
			var normalized = ValidateDirectory(directory, existing);
			bool relocating = existing != null && !SamePath(normalized, existing.Directory);
			EnsureNotRunning(user);
			ProbeWriteAccess(normalized);

			var payloadHash = ReadHash(PayloadHashResource);
			var appHash = ReadHash(AppHashResource);
			var payloadFile = Path.Combine(Path.GetTempPath(), "ACL.Setup." + Guid.NewGuid().ToString("N") + ".exe");
			bool created = false;
			try
			{
				using (var payload = OpenResource(PayloadResource))
				using (var output = new FileStream(payloadFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					created = true;
					payload.CopyTo(output);
				}

				using (var file = File.OpenRead(payloadFile))
				{
					VerifyHash(file, payloadHash, "安装包校验失败。请重新获取安装程序。");
					var current = FindInstallation();
					if (!SameInstallation(existing, current))
						throw new InvalidOperationException("ACL 安装状态已改变。请关闭安装程序后重试。");

					ValidateDirectory(normalized, current);
					EnsureNotRunning(user);

					if (progress != null) progress.Report(InstallPhase.Installing);
					if (relocating)
					{
						MoveInstallation(payloadFile, existing, normalized, appHash, user, progress);
						return;
					}
					string arguments = existing != null ? "/S /UPDATE" : desktopShortcut ? "/S" : "/S /NS /ACLSTARTMENU";
					RunPayload(payloadFile, arguments, normalized);
				}

				if (progress != null) progress.Report(InstallPhase.Verifying);
				VerifyInstallation(normalized, appHash, FindInstallation());
			}
			finally
			{
				if (created)
				{
					try { File.Delete(payloadFile); }
					catch (IOException error) { Trace.TraceWarning(error.Message); }
					catch (UnauthorizedAccessException error) { Trace.TraceWarning(error.Message); }
				}
			}
		}

		private static void RunPayload(string payload, string arguments, string directory)
		{
			// NSIS takes the entire final /D= value as its path, with no quotes.
			var start = new ProcessStartInfo(payload, arguments + " /D=" + directory)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = Path.GetDirectoryName(payload)
			};
			using (var process = Process.Start(start))
			{
				if (process == null)
					throw new InvalidOperationException("无法启动 ACL 安装组件。");
				process.WaitForExit();
				if (process.ExitCode != 0)
					throw new InvalidOperationException("安装组件执行失败，退出代码 " + process.ExitCode + "。");
			}
		}

		private static void VerifyInstallation(string directory, string appHash, ExistingInstallation installed)
		{
			if (installed == null || !SamePath(directory, installed.Directory) || installed.Version != TargetVersion)
				throw new InvalidOperationException("安装完成后无法确认 ACL 的安装位置或版本。");

			EnsureDirectoryChain(directory);
			var executable = Path.Combine(directory, AppFileName);
			CheckInstallFile(executable, true);
			CheckInstallFile(Path.Combine(directory, UninstallerFileName), true);
			using (var file = File.OpenRead(executable))
				VerifyHash(file, appHash, "安装后的 ACL 主程序校验失败。");
		}

		private static bool HasRegistration(RegistryHive hive, RegistryView view)
		{
			using (var root = RegistryKey.OpenBaseKey(hive, view))
			using (var registration = root.OpenSubKey(UninstallKey))
				return registration != null;
		}

		private static ExistingInstallation ReadInstallation(RegistryView view)
		{
			using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
			using (var registration = root.OpenSubKey(UninstallKey))
			{
				if (registration == null)
					return null;

				using (var product = root.OpenSubKey(ProductKey))
				{
					var appName = RegistryString(registration, "MainBinaryName");
					var version = RegistryString(registration, "DisplayVersion");
					if (!SamePath(RegistryString(registration, "Publisher"), "anjiu")
						|| (appName != null && !SamePath(appName, AppFileName))
						|| version == null || product == null)
						throw BadRegistration();

					string directory = RegisteredDirectory(RegistryString(registration, "InstallLocation"));
					if (!SamePath(directory, RegisteredDirectory(RegistryString(product, "")))
						|| !SamePath(Path.Combine(directory, UninstallerFileName), RemoveQuotes(RegistryString(registration, "UninstallString"))))
						throw BadRegistration();
					return new ExistingInstallation(directory, version, AllowsVersion(version));
				}
			}
		}

		private static bool AllowsVersion(string value)
		{
			var match = Regex.Match(value, @"\A(?<core>[0-9]+(?:\.[0-9]+){2,3})(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
			Version release;
			if (!match.Success || !Version.TryParse(match.Groups["core"].Value, out release))
				throw BadRegistration();

			var installed = new Version(release.Major, release.Minor, release.Build, Math.Max(0, release.Revision));
			var target = TargetVersion.Split('-');
			int comparison = installed.CompareTo(Version.Parse(target[0] + ".0"));
			if (comparison != 0)
				return comparison < 0;
			if (target.Length == 1)
				return true;

			ulong currentSequence;
			ulong targetSequence;
			return TryReadHotfixSequence(match.Groups["pre"].Value, out currentSequence)
				&& TryReadHotfixSequence(target[1], out targetSequence)
				&& currentSequence <= targetSequence;
		}

		private static bool TryReadHotfixSequence(string pre, out ulong sequence)
		{
			sequence = 0;
			return Regex.IsMatch(pre, @"\Ahotfix\.[1-9][0-9]*\z")
				&& UInt64.TryParse(pre.Substring("hotfix.".Length), out sequence);
		}

		private static string RegistryString(RegistryKey key, string name)
		{
			object value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
			if (value != null && !(value is string))
				throw BadRegistration();
			return (string)value;
		}

		private static string RemoveQuotes(string value)
		{
			if (value != null && value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
				return value.Substring(1, value.Length - 2);
			return value;
		}

		private static string RegisteredDirectory(string value)
		{
			try { return NormalizeDirectory(RemoveQuotes(value)); }
			catch (InvalidOperationException) { throw BadRegistration(); }
		}

		private static InvalidOperationException BadRegistration()
		{
			return new InvalidOperationException("现有 ACL 的安装登记缺失或不一致。请先用原安装程序修复。");
		}

		private static bool SameInstallation(ExistingInstallation first, ExistingInstallation second)
		{
			if (first == null || second == null)
				return first == second;
			return SamePath(first.Directory, second.Directory) && first.Version == second.Version;
		}

		private static bool SamePath(string left, string right)
		{
			return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
		}

		private static string NormalizeDirectory(string directory)
		{
			if (string.IsNullOrWhiteSpace(directory) || !Regex.IsMatch(directory, @"\A[A-Za-z]:[\\/]"))
				throw new InvalidOperationException("请选择本地磁盘上的完整安装目录。");

			var candidate = directory.Replace('/', '\\').TrimEnd('\\');
			if (candidate.Length <= 2)
				throw new InvalidOperationException("请在磁盘下选择一个安装文件夹。");

			foreach (var part in candidate.Substring(3).Split('\\'))
			{
				if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)
					|| part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
					|| Regex.IsMatch(part, @"\A(?:CON|CONIN\$|CONOUT\$|PRN|AUX|NUL|COM[1-9\u00b9\u00b2\u00b3]|LPT[1-9\u00b9\u00b2\u00b3])(?:\.|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
					throw new InvalidOperationException("安装目录包含 Windows 不支持的文件夹名称。");
			}

			if (candidate.Length + 1 + UninstallerFileName.Length >= 260)
				throw new InvalidOperationException("安装目录过长。请选择较短的路径。");

			var full = Path.GetFullPath(candidate);
			var drive = new DriveInfo(Path.GetPathRoot(full));
			if ((drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable) || !drive.IsReady)
				throw new InvalidOperationException("安装目录所在的本地磁盘不可用。");

			var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			if (SamePath(full, windows) || full.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("请选择 Windows 系统目录之外的安装位置。");
			return full;
		}

		private static void EnsureDirectoryChain(string directory)
		{
			for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
			{
				var attributes = ReadAttributes(current.FullName);
				if (attributes.HasValue && ((attributes.Value & FileAttributes.ReparsePoint) != 0
					|| (attributes.Value & FileAttributes.Directory) == 0))
					throw new InvalidOperationException("安装路径不能经过文件、符号链接或目录联接。");
			}
		}

		private static void CheckInstallFile(string path, bool required)
		{
			var attributes = ReadAttributes(path);
			if ((!attributes.HasValue && required) || (attributes.HasValue
				&& (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0))
				throw new InvalidOperationException("安装文件缺失，或已被替换为目录或链接。");
		}

		private static FileAttributes? ReadAttributes(string path)
		{
			try { return File.GetAttributes(path); }
			catch (FileNotFoundException) { return null; }
			catch (DirectoryNotFoundException) { return null; }
		}

		private static void ProbeWriteAccess(string directory)
		{
			var ancestor = new DirectoryInfo(directory);
			while (!ancestor.Exists)
				ancestor = ancestor.Parent;

			var probe = Path.Combine(ancestor.FullName, Path.GetRandomFileName());
			try
			{
				using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
				{
				}
			}
			catch (UnauthorizedAccessException)
			{
				throw new InvalidOperationException("当前用户无法写入安装目录。请选择有写入权限的目录。");
			}
		}

		private static Stream OpenResource(string name)
		{
			var stream = typeof(InstallerBackend).Assembly.GetManifestResourceStream(name);
			if (stream == null)
				throw new InvalidOperationException("安装包内缺少必要文件。请重新获取安装程序。");
			return stream;
		}

		private static string ReadHash(string resource)
		{
			using (var reader = new StreamReader(OpenResource(resource), Encoding.ASCII))
			{
				var hash = reader.ReadToEnd().Trim();
				if (!Regex.IsMatch(hash, @"\A[0-9A-Fa-f]{64}\z"))
					throw new InvalidOperationException("安装包的校验信息无效。请重新获取安装程序。");
				return hash;
			}
		}

		private static string ReadTargetVersion()
		{
			using (var reader = new StreamReader(OpenResource("AclSetup.Version"), Encoding.ASCII))
			{
				var value = reader.ReadToEnd().Trim();
				var parts = value.Split('-');
				Version version;
				ulong sequence;
				if (!Version.TryParse(parts[0], out version) || version.Build < 0
					|| version.Revision >= 0 || version.ToString(3) != parts[0]
					|| parts.Length > 2 || (parts.Length == 2 && !TryReadHotfixSequence(parts[1], out sequence)))
					throw new InvalidOperationException("安装包版本信息无效。请重新获取安装程序。");
				return value;
			}
		}

		private static void VerifyHash(Stream stream, string expectedHash, string error)
		{
			using (var sha256 = SHA256.Create())
			{
				var actualHash = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", "");
				if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
					throw new InvalidOperationException(error);
			}
		}

		private static void EnsureNotRunning(SecurityIdentifier user)
		{
			if (IsLauncherRunning(user))
				throw new InvalidOperationException("ACL 正在运行。请退出启动器后重试。");
		}

		private static bool IsLauncherRunning(SecurityIdentifier user)
		{
			int session;
			using (var current = Process.GetCurrentProcess())
				session = current.SessionId;

			var processes = Process.GetProcessesByName("ACL");
			try
			{
				foreach (var process in processes)
				{
					bool running;
					try
					{
						var owner = ProcessOwner(process.Id);
						running = !process.HasExited && (owner == null ? process.SessionId == session : user.Equals(owner));
					}
					catch (InvalidOperationException) { continue; }
					catch (Win32Exception) { running = true; }
					if (running)
						return true;
				}
				return false;
			}
			finally
			{
				foreach (var process in processes)
					process.Dispose();
			}
		}

		private static SecurityIdentifier ProcessOwner(int processId)
		{
			const uint queryLimitedInformation = 0x1000;
			const uint tokenQuery = 0x0008;
			IntPtr process = OpenProcess(queryLimitedInformation, false, processId);
			if (process == IntPtr.Zero)
				return null;

			try
			{
				IntPtr token;
				if (!OpenProcessToken(process, tokenQuery, out token))
					return null;

				try
				{
					using (var identity = new WindowsIdentity(token))
						return identity.User;
				}
				finally { CloseHandle(token); }
			}
			finally { CloseHandle(process); }
		}

		[DllImport("kernel32.dll")]
		private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

		[DllImport("advapi32.dll")]
		private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

		[DllImport("kernel32.dll")]
		private static extern bool CloseHandle(IntPtr handle);
	}
}
