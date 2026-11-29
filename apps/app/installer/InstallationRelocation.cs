using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace AclSetup
{
	internal sealed partial class InstallerBackend
	{
		private static string RelocationHome
		{
			get
			{
				return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
					"ACL-Installer-Recovery");
			}
		}

		private void MoveInstallation(string payload, ExistingInstallation previous, string destination, string appHash,
			SecurityIdentifier user, IProgress<InstallPhase> progress)
		{
			if (FileVersionInfo.GetVersionInfo(payload).PrivateBuild != "ACL-NSIS-Stage-v1")
				throw new InvalidOperationException("此安装包缺少迁移组件，请使用更新的安装器。");

			EnsureDirectoryChain(RelocationHome);
			var recovery = Path.Combine(RelocationHome, "move-" + Guid.NewGuid().ToString("N"));
			var staging = Path.Combine(recovery, "stage");
			Directory.CreateDirectory(staging);
			var marker = Path.Combine(staging, ".acl-setup-stage");
			try
			{
				using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write)) { }
				RunPayload(payload, "/S /UPDATE /ACLSTAGE", staging);
				var current = ReadCurrentInstallation();
				if (!SameInstallation(previous, current))
					throw new InvalidOperationException("ACL 安装状态已改变。请关闭安装器后重试。");
				ValidateDirectory(destination, current);
				EnsureNotRunning(user);
				var shortcuts = new[] {
					Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
					Environment.GetFolderPath(Environment.SpecialFolder.Programs)
				}.Where(folder => !String.IsNullOrEmpty(folder))
					.Select(folder => Path.Combine(folder, "ACL.lnk")).Distinct(StringComparer.OrdinalIgnoreCase);

				using (var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
					CommitRelocation(registry, previous, destination, staging, recovery,
						Path.Combine(RelocationHome, "pending.txt"), shortcuts, appHash, () =>
						{
							if (progress != null) progress.Report(InstallPhase.Verifying);
							VerifyInstallation(destination, appHash, ReadCurrentInstallation());
						});
			}
			finally
			{
				try
				{
					File.Delete(marker);
					File.Delete(Path.Combine(staging, AppFileName));
					File.Delete(Path.Combine(staging, UninstallerFileName));
					if (Directory.Exists(staging)) Directory.Delete(staging);
				}
				catch (IOException error) { Trace.TraceWarning(error.Message); }
				catch (UnauthorizedAccessException error) { Trace.TraceWarning(error.Message); }
			}
		}

		internal static void CommitRelocation(RegistryKey registry, ExistingInstallation previous, string destination,
			string staging, string recovery, string pending, IEnumerable<string> shortcuts, string appHash, Action verify)
		{
			EnsureNoLocalAppDataForRelocation(previous.Directory);
			var oldApp = Path.Combine(previous.Directory, AppFileName);
			var oldUninstaller = Path.Combine(previous.Directory, UninstallerFileName);
			var stagedApp = Path.Combine(staging, AppFileName);
			var stagedUninstaller = Path.Combine(staging, UninstallerFileName);
			var newApp = Path.Combine(destination, AppFileName);
			var newUninstaller = Path.Combine(destination, UninstallerFileName);
			foreach (var file in new[] { oldApp, oldUninstaller, stagedApp, stagedUninstaller })
				CheckInstallFile(file, true);
			using (var file = File.OpenRead(stagedApp))
				VerifyHash(file, appHash, "待安装的 ACL 主程序校验失败。");
			var uninstallerHash = Fingerprint(stagedUninstaller);

			var backupApp = BackupName(previous.Directory);
			var backupUninstaller = BackupName(previous.Directory);
			var inactiveUninstaller = BackupName(destination);
			var values = CollectRegistryEdits(registry, previous, destination);
			var links = new List<ShortcutEdit>();
			foreach (var path in shortcuts)
			{
				var edit = PrepareShortcut(path, oldApp, newApp, previous.Directory, destination, recovery, links.Count);
				if (edit != null) links.Add(edit);
			}

			var record = new StringBuilder();
			record.AppendLine("ACL 安装位置恢复记录");
			record.AppendLine("原安装位置: " + previous.Directory);
			record.AppendLine("新安装位置: " + destination);
			record.AppendLine(backupApp + " -> " + oldApp);
			record.AppendLine(backupUninstaller + " -> " + oldUninstaller);
			record.AppendLine("新建程序文件: " + newApp);
			record.AppendLine("新建卸载程序: " + newUninstaller);
			record.AppendLine("临时卸载程序: " + inactiveUninstaller);
			foreach (var edit in values)
				record.AppendLine("HKCU\\" + edit.Key + " [" + edit.Name + "] = " + edit.Before);
			foreach (var link in links)
				record.AppendLine(link.Backup + " -> " + link.Path);
			var recordPath = Path.Combine(recovery, "record.txt");
			File.WriteAllText(recordPath, record.ToString(), new UTF8Encoding(false));
			var pendingDraft = Path.Combine(recovery, "pending.txt");
			File.Copy(recordPath, pendingDraft, false);
			File.Move(pendingDraft, pending);

			var undo = new Stack<Action>();
			try
			{
				EnsureDirectoryChain(destination);
				RequireEmptyDirectory(destination);
				bool newDirectory = !Directory.Exists(destination);
				Directory.CreateDirectory(destination);
				if (newDirectory)
					undo.Push(() =>
					{
						if (Directory.Exists(destination) && !Directory.EnumerateFileSystemEntries(destination).Any())
							Directory.Delete(destination);
					});

				// Keep the new uninstaller inactive until the registered install changes locations.
				CopyNew(stagedApp, newApp, undo);
				CopyNew(stagedUninstaller, inactiveUninstaller, undo);
				using (var file = File.OpenRead(newApp))
					VerifyHash(file, appHash, "新目录中的 ACL 主程序校验失败。");
				using (var file = File.OpenRead(inactiveUninstaller))
					VerifyHash(file, uninstallerHash, "新目录中的卸载程序校验失败。");

				MoveFile(oldUninstaller, backupUninstaller, undo);
				MoveFile(oldApp, backupApp, undo);
				foreach (var value in values) ApplyRegistryEdit(registry, value, undo);
				foreach (var link in links) ApplyShortcutEdit(link, undo);
				MoveFile(inactiveUninstaller, newUninstaller, undo);
				verify();
				File.Delete(pending);
			}
			catch (Exception failure)
			{
				var rollbackErrors = new List<string>();
				while (undo.Count > 0)
				{
					try { undo.Pop()(); }
					catch (Exception error) { rollbackErrors.Add(error.Message); }
				}
				if (rollbackErrors.Count == 0)
					File.Delete(pending);
				else
					throw new InvalidOperationException("迁移中断，部分恢复操作失败。恢复记录：" + pending +
						Environment.NewLine + String.Join(Environment.NewLine, rollbackErrors), failure);
				throw;
			}
		}

		private static string Fingerprint(string path)
		{
			using (var file = File.OpenRead(path))
			using (var hash = SHA256.Create())
				return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "");
		}

		private static string BackupName(string directory)
		{
			return Path.Combine(directory, Path.GetFileNameWithoutExtension(Path.GetRandomFileName()) + ".bak");
		}

		private static void CopyNew(string source, string destination, Stack<Action> undo)
		{
			using (var input = File.OpenRead(source))
			using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
			{
				undo.Push(() =>
				{
					CheckInstallFile(destination, false);
					File.Delete(destination);
				});
				input.CopyTo(output);
			}
		}

		private static void MoveFile(string source, string destination, Stack<Action> undo)
		{
			CheckInstallFile(source, true);
			File.Move(source, destination);
			undo.Push(() =>
			{
				CheckInstallFile(destination, true);
				File.Move(destination, source);
			});
		}

		private sealed class RegistryEdit
		{
			public string Key, Name, Before, After;
			public RegistryValueKind Kind;
		}

		private static List<RegistryEdit> CollectRegistryEdits(RegistryKey registry, ExistingInstallation previous, string destination)
		{
			var list = new List<RegistryEdit>();
			var source = previous.Directory;
			var oldApp = Path.Combine(source, AppFileName);
			var newApp = Path.Combine(destination, AppFileName);
			var oldUninstaller = Path.Combine(source, UninstallerFileName);
			var newUninstaller = Path.Combine(destination, UninstallerFileName);
			AddRegistryEdit(list, registry, ProductKey, "", value => SamePath(RegisteredDirectory(value), source) ? destination : null, true);
			AddRegistryEdit(list, registry, UninstallKey, "InstallLocation",
				value => SamePath(RegisteredDirectory(value), source) ? "\"" + destination + "\"" : null, true);
			AddRegistryEdit(list, registry, UninstallKey, "UninstallString",
				value => SamePath(RemoveQuotes(value), oldUninstaller) ? "\"" + newUninstaller + "\"" : null, true);
			AddRegistryEdit(list, registry, UninstallKey, "DisplayVersion", value => value == previous.Version ? TargetVersion : null, true);
			AddRegistryEdit(list, registry, UninstallKey, "DisplayIcon", value => ReplaceExecutable(value, oldApp, newApp), false);
			foreach (var key in new[] { @"Software\Classes\mrpack", @"Software\Classes\modrinth" })
			{
				AddRegistryEdit(list, registry, key + @"\DefaultIcon", "", value => ReplaceExecutable(value, oldApp, newApp), false);
				AddRegistryEdit(list, registry, key + @"\shell\open\command", "", value => ReplaceExecutable(value, oldApp, newApp), false);
			}
			AddRegistryEdit(list, registry, @"Software\Microsoft\Windows\CurrentVersion\Run", "ACL",
				value => ReplaceExecutable(value, oldApp, newApp), false);
			return list;
		}

		private static string ReplaceExecutable(string value, string before, string after)
		{
			if (value.StartsWith("\"" + before + "\"", StringComparison.OrdinalIgnoreCase))
				return "\"" + after + "\"" + value.Substring(before.Length + 2);
			if (value.StartsWith(before, StringComparison.OrdinalIgnoreCase) &&
				(value.Length == before.Length || value[before.Length] == ',' || value[before.Length] == ' '))
				return (after.Contains(" ") ? "\"" + after + "\"" : after) + value.Substring(before.Length);
			return null;
		}

		private static void AddRegistryEdit(List<RegistryEdit> list, RegistryKey registry, string path, string name,
			Func<string, string> replace, bool required)
		{
			using (var key = registry.OpenSubKey(path))
			{
				var value = key == null ? null : key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
				var replacement = value == null ? null : replace(value);
				if (replacement == null && required)
					throw BadRegistration();
				if (replacement != null && replacement != value)
					list.Add(new RegistryEdit { Key = path, Name = name, Before = value, After = replacement, Kind = key.GetValueKind(name) });
			}
		}

		private static void ApplyRegistryEdit(RegistryKey registry, RegistryEdit edit, Stack<Action> undo)
		{
			undo.Push(() => WriteRegistryValue(registry, edit, edit.After, edit.Before));
			WriteRegistryValue(registry, edit, edit.Before, edit.After);
		}

		private static void WriteRegistryValue(RegistryKey registry, RegistryEdit edit, string expected, string replacement)
		{
			using (var key = registry.OpenSubKey(edit.Key, true))
			{
				var value = key == null ? null : RegistryString(key, edit.Name);
				if (value == replacement) return;
				if (value != expected)
					throw new InvalidOperationException("Windows 安装登记已被其他程序修改：" + edit.Key);
				key.SetValue(edit.Name, replacement, edit.Kind);
			}
		}

		private sealed class ShortcutEdit
		{
			public string Path, Backup;
			public byte[] Before, After;
		}

		private static ShortcutEdit PrepareShortcut(string path, string from, string to, string oldDirectory,
			string newDirectory, string recovery, int index)
		{
			if (!File.Exists(path)) return null;
			CheckInstallFile(path, true);
			var before = File.ReadAllBytes(path);
			var com = new ShellLink();
			try
			{
				var persist = (IPersistFile)com;
				persist.Load(path, 0);
				var link = (IShellLink)com;
				var value = new StringBuilder(1024);
				link.GetPath(value, value.Capacity, IntPtr.Zero, 4);
				if (!SamePath(value.ToString(), from)) return null;
				link.SetPath(to);
				value.Clear();
				link.GetWorkingDirectory(value, value.Capacity);
				if (SamePath(value.ToString(), oldDirectory)) link.SetWorkingDirectory(newDirectory);
				value.Clear();
				int icon;
				link.GetIconLocation(value, value.Capacity, out icon);
				if (SamePath(RemoveQuotes(value.ToString()), from)) link.SetIconLocation(to, icon);

				var stagedLink = Path.Combine(recovery, "link-" + index + ".lnk");
				var backup = stagedLink + ".bak";
				File.WriteAllBytes(backup, before);
				persist.Save(stagedLink, false);
				return new ShortcutEdit { Path = path, Before = before, After = File.ReadAllBytes(stagedLink), Backup = backup };
			}
			finally { Marshal.FinalReleaseComObject(com); }
		}

		private static void ApplyShortcutEdit(ShortcutEdit link, Stack<Action> undo)
		{
			undo.Push(() => WriteShortcut(link.Path, link.After, link.Before));
			WriteShortcut(link.Path, link.Before, link.After);
		}

		private static void WriteShortcut(string path, byte[] expected, byte[] replacement)
		{
			CheckInstallFile(path, true);
			var current = File.ReadAllBytes(path);
			if (current.SequenceEqual(replacement)) return;
			if (!current.SequenceEqual(expected))
				throw new InvalidOperationException("ACL 快捷方式已被其他程序修改：" + path);
			var temporary = BackupName(Path.GetDirectoryName(path));
			bool created = false;
			try
			{
				using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
				{
					created = true;
					file.Write(replacement, 0, replacement.Length);
				}
				File.Replace(temporary, path, null);
			}
			finally { if (created && File.Exists(temporary)) File.Delete(temporary); }
		}

		[ComImport, Guid("00021401-0000-0000-C000-000000000046")]
		private class ShellLink { }

		[ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IShellLink
		{
			void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, IntPtr data, int flags);
			void GetIDList(out IntPtr id);
			void SetIDList(IntPtr id);
			void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int length);
			void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
			void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length);
			void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
			void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
			void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
			void GetHotkey(out short hotkey);
			void SetHotkey(short hotkey);
			void GetShowCmd(out int show);
			void SetShowCmd(int show);
			void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int icon);
			void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int icon);
			void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, int reserved);
			void Resolve(IntPtr window, int flags);
			void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
		}
	}
}
