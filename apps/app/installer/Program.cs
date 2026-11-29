using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("AnjiuCraftLauncher · ACL安装程序")]
[assembly: AssemblyCompany("ANJIU")]
[assembly: AssemblyProduct("ACL")]

namespace AclSetup
{
	internal sealed class InstallerWindow : InstallerChrome
	{
		private readonly InstallerBackend backend = new InstallerBackend();
		private readonly TextBlock heading;
		private readonly TextBlock status;
		private readonly TextBlock error;
		private readonly TextBox directory;
		private readonly Button browse;
		private readonly Button install;
		private readonly Button launch;
		private readonly Button secondary;
		private readonly Button close;
		private readonly CheckBox desktopShortcut;
		private readonly FrameworkElement form;
		private readonly FrameworkElement progress;
		private ExistingInstallation existing;
		private string installedDirectory;
		private bool busy;
		private bool loadingSucceeded;

		public InstallerWindow()
		{
			heading = Element<TextBlock>("Heading");
			status = Element<TextBlock>("Status");
			error = Element<TextBlock>("ErrorText");
			directory = Element<TextBox>("DirectoryBox");
			browse = Element<Button>("BrowseButton");
			install = Element<Button>("InstallButton");
			launch = Element<Button>("LaunchButton");
			secondary = Element<Button>("SecondaryButton");
			close = Element<Button>("CloseButton");
			desktopShortcut = Element<CheckBox>("DesktopShortcut");
			form = Element<FrameworkElement>("InstallForm");
			progress = Element<FrameworkElement>("InstallProgress");

			Element<TextBlock>("BuildLabel").Text = "Windows x64  ·  v" + InstallerBackend.TargetVersion;
			window.Loaded += (sender, args) =>
			{
				LoadInstallation();
				RevealWindow();
			};
			window.Closing += PreventClosingDuringInstallation;
			close.Click += (sender, args) => window.Close();
			secondary.Click += (sender, args) => window.Close();
			browse.Click += (sender, args) => Browse();
			directory.TextChanged += (sender, args) =>
			{
				if (!busy && installedDirectory == null)
					UpdatePathSelection();
			};
			install.Click += async (sender, args) => await StartInstallation();
			launch.Click += (sender, args) => Launch();
		}

		private void LoadInstallation()
		{
			try
			{
				existing = backend.FindInstallation();
				loadingSucceeded = true;
				directory.Text = existing == null ? backend.DefaultDirectory : existing.Directory;
				ShowOptions();
			}
			catch (Exception exception)
			{
				loadingSucceeded = false;
				directory.IsReadOnly = true;
				browse.IsEnabled = false;
				ShowError(exception.Message);
			}
		}

		private void ShowOptions()
		{
			form.Visibility = Visibility.Visible;
			progress.Visibility = Visibility.Collapsed;
			directory.IsReadOnly = !loadingSucceeded || (existing != null && !existing.CanInstall);
			browse.Visibility = directory.IsReadOnly ? Visibility.Collapsed : Visibility.Visible;
			desktopShortcut.Visibility = existing == null ? Visibility.Visible : Visibility.Collapsed;
			if (existing == null)
			{
				heading.Text = "安装 ACL 启动器";
				install.Content = "立即安装";
				SetStatus(null);
			}
			else
			{
				heading.Text = "已检测到 ACL";
				UpdatePathSelection();
			}
			SetBusy(false);
		}

		private bool SelectsAnotherDirectory(string path)
		{
			return existing != null && !String.IsNullOrWhiteSpace(path) &&
				!String.Equals(path.Replace('/', '\\').TrimEnd('\\'), existing.Directory, StringComparison.OrdinalIgnoreCase);
		}

		private void UpdatePathSelection()
		{
			if (existing == null)
				return;

			if (!existing.CanInstall)
			{
				SetStatus("当前版本 " + existing.Version + " 高于此安装包版本。");
				return;
			}

			var moving = SelectsAnotherDirectory(directory.Text);
			install.Content = moving ? "迁移到新位置" : "安装到现有位置";
			SetStatus(moving ? "ACL 程序将迁移到新目录，实例、账号和设置保留。" :
				"当前版本 " + existing.Version + "。可保留原位置，或选择新目录。");
		}

		private void Browse()
		{
			using (var dialog = new Forms.FolderBrowserDialog())
			{
				dialog.Description = "选择 ACL 的安装位置";
				dialog.ShowNewFolderButton = true;
				if (Directory.Exists(directory.Text))
					dialog.SelectedPath = directory.Text;
				if (dialog.ShowDialog(new DialogOwner(new WindowInteropHelper(window).Handle)) == Forms.DialogResult.OK)
				{
					directory.Text = dialog.SelectedPath;
					ShowError(null);
				}
			}
		}

		private async Task StartInstallation()
		{
			if (busy || !loadingSucceeded)
				return;

			var started = false;
			try
			{
				var location = backend.ValidateDirectory(directory.Text, existing);
				var moving = SelectsAnotherDirectory(location);
				directory.Text = location;
				ShowError(null);
				form.Visibility = Visibility.Collapsed;
				progress.Visibility = Visibility.Visible;
				heading.Text = moving ? "正在更换安装位置" : "正在安装 ACL";
				SetBusy(true);
				ReportPhase(InstallPhase.Preparing, moving);
				Reveal(progress, 6, 560);
				started = true;
				await backend.InstallAsync(location, desktopShortcut.IsChecked == true,
					new Progress<InstallPhase>(phase => ReportPhase(phase, moving)));
				installedDirectory = location;
				progress.Visibility = Visibility.Collapsed;
				var success = Element<Border>("SuccessMark");
				success.Visibility = Visibility.Visible;
				Reveal(success, 8, 680);
				heading.Text = moving ? "安装位置已更换" : "ACL 安装完成";
				SetStatus(location);
				install.Visibility = Visibility.Collapsed;
				secondary.Content = "完成";
				launch.Visibility = Visibility.Visible;
			}
			catch (Exception exception)
			{
				var message = exception.Message;
				if (started)
				{
					try { existing = backend.FindInstallation(); }
					catch (Exception refreshError)
					{
						loadingSucceeded = false;
						message += Environment.NewLine + refreshError.Message;
					}
				}
				ShowOptions();
				ShowError(message);
			}
			finally
			{
				SetBusy(false);
			}
		}

		private void ReportPhase(InstallPhase phase, bool moving)
		{
			if (!busy || progress.Visibility != Visibility.Visible)
				return;

			switch (phase)
			{
				case InstallPhase.Preparing:
					SetStatus("正在准备并校验安装文件…");
					break;
				case InstallPhase.Installing:
					SetStatus(moving ? "正在准备并切换 ACL 安装位置…" : "正在写入 ACL 安装文件…");
					break;
				case InstallPhase.Verifying:
					SetStatus("正在核对安装结果…");
					break;
			}
		}

		private void Launch()
		{
			if (installedDirectory == null)
				return;

			try
			{
				backend.Launch(installedDirectory);
				window.Close();
			}
			catch (Exception exception)
			{
				ShowError(exception.Message);
			}
		}

		private void SetBusy(bool value)
		{
			busy = value;
			install.IsEnabled = !value && loadingSucceeded && (existing == null || existing.CanInstall);
			secondary.IsEnabled = !value;
			close.IsEnabled = !value;
			if (value)
				install.Visibility = Visibility.Collapsed;
			else if (installedDirectory == null)
				install.Visibility = Visibility.Visible;
		}

		private void PreventClosingDuringInstallation(object sender, CancelEventArgs args)
		{
			if (busy)
				args.Cancel = true;
		}

		private void SetStatus(string message)
		{
			status.Text = message ?? String.Empty;
			status.Visibility = String.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
		}

		private void ShowError(string message)
		{
			error.Text = message ?? String.Empty;
			error.Visibility = String.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
		}

		private sealed class DialogOwner : Forms.IWin32Window
		{
			public DialogOwner(IntPtr window) { Handle = window; }
			public IntPtr Handle { get; private set; }
		}
	}

	internal static class Program
	{
		[STAThread]
		private static void Main()
		{
			try
			{
				var app = new Application();
				var setup = new InstallerWindow();
				app.Run(setup.Window);
			}
			catch (Exception error)
			{
				MessageBox.Show(error.Message, "AnjiuCraftLauncher · ACL安装程序", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}
	}
}
