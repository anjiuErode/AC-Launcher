using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

[assembly: AssemblyTitle("AnjiuCraftLauncher · ACL卸载程序")]
[assembly: AssemblyCompany("ANJIU")]
[assembly: AssemblyProduct("ACL")]

namespace AclSetup
{
	internal sealed class UninstallWindow : InstallerChrome
	{
		public const string Title = "AnjiuCraftLauncher · ACL卸载程序";
		private const string DataMessage = "将移除 ACL 程序和快捷方式，保留游戏实例、账号和设置。";
		private readonly TextBlock heading;
		private readonly TextBlock status;
		private readonly TextBlock error;
		private readonly Button uninstall;
		private readonly Button cancel;
		private readonly Button close;
		private readonly FrameworkElement location;
		private readonly FrameworkElement progress;
		private readonly UninstallBackend backend;
		private bool busy;

		public UninstallWindow(string directory, string enginePath)
		{
			Result = 1;
			backend = new UninstallBackend(directory, enginePath);
			window.Title = Title;
			heading = Element<TextBlock>("Heading");
			status = Element<TextBlock>("Status");
			error = Element<TextBlock>("ErrorText");
			uninstall = Element<Button>("InstallButton");
			cancel = Element<Button>("SecondaryButton");
			close = Element<Button>("CloseButton");
			location = Element<FrameworkElement>("InstallForm");
			progress = Element<FrameworkElement>("InstallProgress");
			var locationText = Element<TextBox>("DirectoryBox");
			locationText.IsReadOnly = true;
			Element<Button>("BrowseButton").Visibility = Visibility.Collapsed;
			Element<CheckBox>("DesktopShortcut").Visibility = Visibility.Collapsed;
			AutomationProperties.SetName(Element<ProgressBar>("OperationProgress"), "卸载进度");

			heading.Text = "卸载 ACL 启动器";
			status.Text = DataMessage;
			status.Visibility = Visibility.Visible;
			uninstall.Content = "卸载 ACL";
			uninstall.Click += async (sender, args) => await Uninstall();
			cancel.Click += (sender, args) => window.Close();
			close.Click += (sender, args) => window.Close();
			window.PreviewKeyDown += (sender, args) =>
			{
				if (!busy && args.Key == Key.Escape)
				{
					args.Handled = true;
					window.Close();
				}
			};
			window.Closing += (sender, args) => args.Cancel = busy;
			window.Loaded += (sender, args) =>
			{
				var buildLabel = Element<TextBlock>("BuildLabel");
				try
				{
					buildLabel.Text = "Windows x64  ·  v" + backend.ReadInstallation().Version;
					locationText.Text = directory;
					uninstall.IsEnabled = true;
				}
				catch (Exception exception)
				{
					Result = 2;
					buildLabel.Visibility = Visibility.Collapsed;
					heading.Text = "无法卸载 ACL";
					status.Visibility = Visibility.Collapsed;
					location.Visibility = Visibility.Collapsed;
					uninstall.Visibility = Visibility.Collapsed;
					cancel.Content = "关闭";
					ShowError(exception.Message);
				}
				cancel.Focus();
				RevealWindow();
			};
		}

		public int Result { get; private set; }

		private async Task Uninstall()
		{
			busy = true;
			cancel.IsEnabled = false;
			close.IsEnabled = false;
			uninstall.Visibility = Visibility.Collapsed;
			location.Visibility = Visibility.Collapsed;
			error.Visibility = Visibility.Collapsed;
			progress.Visibility = Visibility.Visible;
			heading.Text = "正在卸载 ACL";
			status.Text = "正在移除程序并检查卸载结果…";
			Reveal(progress, 6, 560);
			try
			{
				await Task.Run(() => backend.Uninstall());
				Result = 0;
				var success = Element<Border>("SuccessMark");
				success.Visibility = Visibility.Visible;
				Reveal(success, 8, 680);
				heading.Text = "ACL 卸载完成";
				status.Text = "游戏实例、账号和设置已保留。";
				cancel.Content = "完成";
			}
			catch (Exception exception)
			{
				Result = 2;
				heading.Text = "卸载 ACL 启动器";
				status.Text = DataMessage;
				location.Visibility = Visibility.Visible;
				uninstall.Visibility = Visibility.Visible;
				ShowError(exception.Message);
			}
			finally
			{
				progress.Visibility = Visibility.Collapsed;
				busy = false;
				cancel.IsEnabled = true;
				close.IsEnabled = true;
				cancel.Focus();
			}
		}

		private void ShowError(string message)
		{
			error.Text = message;
			error.Visibility = Visibility.Visible;
		}
	}

	internal sealed class UninstallBackend
	{
		private const string UninstallRegistry = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
		private const string UninstallerFileName = "uninstall.exe";
		private readonly string directory;
		private readonly string enginePath;

		public UninstallBackend(string directory, string enginePath)
		{
			this.directory = directory;
			this.enginePath = enginePath;
		}

		internal sealed class Registration
		{
			public string Key;
			public string MainFile;
			public string NativeFile;
			public string Version;
		}

		public Registration ReadInstallation()
		{
			ValidateLocation();
			string nativeFile = Path.Combine(directory, UninstallerFileName);
			RequireFile(nativeFile);
			var engineVersion = FileVersionInfo.GetVersionInfo(enginePath);
			string product = engineVersion.ProductName;
			if (!IsSegment(product) || engineVersion.PrivateBuild != "ACL-NSIS-Stage-v1")
				throw BadRegistration();
			if (SamePath(product, "ACL"))
			{
				var pending = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
					"ACL-Installer-Recovery", "pending.txt");
				if (ReadAttributes(pending).HasValue)
					throw new InvalidOperationException("检测到上次安装目录迁移未完成。请根据恢复记录检查后重试：" + pending);
			}

			string key = UninstallRegistry + product;
			using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
			using (var registration = root.OpenSubKey(key))
			{
				if (registration == null)
					throw BadRegistration();
				string publisher = RegistryString(registration, "Publisher");
				string fileName = RegistryString(registration, "MainBinaryName");
				string version = RegistryString(registration, "DisplayVersion");
				if (!IsSegment(publisher) || !IsSegment(fileName) || String.IsNullOrWhiteSpace(version) ||
					!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || SamePath(fileName, UninstallerFileName) ||
					!SamePath(RegistryString(registration, "DisplayName"), product) ||
					!SamePath(RegistryString(registration, "InstallLocation"), directory) ||
					!SamePath(RegistryString(registration, "UninstallString"), nativeFile))
					throw BadRegistration();

				using (var owner = root.OpenSubKey(@"Software\" + publisher + "\\" + product))
				{
					if (owner == null || !SamePath(RegistryString(owner, ""), directory))
						throw BadRegistration();
				}

				string mainFile = Path.Combine(directory, fileName);
				RequireFile(mainFile);
				using (var installed = File.OpenRead(nativeFile))
				using (var running = File.OpenRead(enginePath))
				using (var sha = SHA256.Create())
				{
					if (installed.Length != running.Length || !sha.ComputeHash(installed).SequenceEqual(sha.ComputeHash(running)))
						throw BadRegistration();
				}

				return new Registration { Key = key, MainFile = mainFile, NativeFile = nativeFile, Version = version };
			}
		}

		public void Uninstall()
		{
			using (var identity = WindowsIdentity.GetCurrent())
			using (var mutex = new Mutex(false, @"Global\com.anjiu.acl.Setup." + identity.User.Value))
			{
				bool acquired;
				try { acquired = mutex.WaitOne(0); }
				catch (AbandonedMutexException) { acquired = true; }
				if (!acquired)
					throw new InvalidOperationException("另一个 ACL 安装或卸载程序正在运行。");

				try
				{
					var installation = ReadInstallation();
					RunEngine();
					using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
					using (var remaining = root.OpenSubKey(installation.Key))
					{
						if (ReadAttributes(installation.MainFile).HasValue || ReadAttributes(installation.NativeFile).HasValue || remaining != null)
							throw new InvalidOperationException("部分程序文件或卸载登记仍存在，无法确认卸载完成。");
					}
				}
				finally { mutex.ReleaseMutex(); }
			}
		}

		private void RunEngine()
		{
			// Execute outside the install directory so the original uninstaller can be removed.
			var temporary = Path.GetDirectoryName(typeof(UninstallBackend).Assembly.Location);
			var staged = Path.Combine(temporary, "engine-" + Guid.NewGuid().ToString("N") + ".exe");
			File.Copy(enginePath, staged, false);
			var start = new ProcessStartInfo(staged, "/S /ACLUNINSTALLUI _?=" + directory)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = temporary
			};
			using (var process = Process.Start(start))
			{
				if (process == null)
					throw new InvalidOperationException("无法启动 ACL 卸载组件。");
				process.WaitForExit();
				if (process.ExitCode == 23)
					throw new InvalidOperationException("ACL 正在运行。请退出启动器后重试。");
				if (process.ExitCode != 0)
					throw new InvalidOperationException("卸载组件执行失败，退出代码 " + process.ExitCode + "。");
			}
		}

		private void ValidateLocation()
		{
			var full = Path.GetFullPath(directory);
			var root = Path.GetPathRoot(full);
			if (root.Length != 3 || root[1] != ':' || !SamePath(full, directory) || SamePath(root, full))
				throw BadRegistration();
			var system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
			if (SamePath(system, full) || full.StartsWith(system + "\\", StringComparison.OrdinalIgnoreCase))
				throw BadRegistration();

			for (var current = new DirectoryInfo(full); current != null; current = current.Parent)
			{
				var attributes = ReadAttributes(current.FullName);
				if (!attributes.HasValue || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
					throw BadRegistration();
			}
		}

		private static void RequireFile(string path)
		{
			var attributes = ReadAttributes(path);
			if (!attributes.HasValue || (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
				throw BadRegistration();
		}

		private static FileAttributes? ReadAttributes(string path)
		{
			try { return File.GetAttributes(path); }
			catch (FileNotFoundException) { return null; }
			catch (DirectoryNotFoundException) { return null; }
		}

		private static string RegistryString(RegistryKey key, string name)
		{
			return key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
		}

		private static bool IsSegment(string value)
		{
			return !String.IsNullOrWhiteSpace(value) && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
				!value.EndsWith(".", StringComparison.Ordinal) && !value.EndsWith(" ", StringComparison.Ordinal);
		}

		private static bool SamePath(string left, string right)
		{
			return left != null && String.Equals(left.Trim('"').TrimEnd('\\'), right.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
		}

		private static InvalidOperationException BadRegistration()
		{
			return new InvalidOperationException("ACL 的安装登记或程序文件不一致。请使用对应版本的安装包修复后重试。");
		}
	}

	internal static class UninstallProgram
	{
		[STAThread]
		private static int Main(string[] args)
		{
			try
			{
				if (args.Length != 2)
					throw new InvalidOperationException("请从 Windows 已安装的应用或 ACL 安装目录启动卸载程序。");
				var app = new Application();
				var uninstaller = new UninstallWindow(args[0], args[1]);
				app.Run(uninstaller.Window);
				return uninstaller.Result;
			}
			catch (Exception exception)
			{
				MessageBox.Show(exception.Message, UninstallWindow.Title, MessageBoxButton.OK, MessageBoxImage.Error);
				return 2;
			}
		}
	}
}
