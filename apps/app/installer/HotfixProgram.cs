using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace AclSetup
{
	internal static class HotfixProgram
	{
		private static int Main(string[] args)
		{
			try
			{
				var update = UpdateInvocation.Parse(args);
				if (update == null)
					throw new ArgumentException("This package requires /UPDATE.");

				new InstallerBackend().ApplyHotfix(update);
				return 0;
			}
			catch (Exception error)
			{
				Record("failed " + error.Message);
				return 1;
			}
		}

		internal static void Record(string message)
		{
			try
			{
				File.AppendAllText(Path.Combine(Path.GetTempPath(), "ACL-hotfix.log"),
					DateTime.UtcNow.ToString("o") + " " + message.Replace('\r', ' ').Replace('\n', ' ') + Environment.NewLine);
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}
	}

	internal sealed partial class InstallerBackend
	{
		internal void ApplyHotfix(UpdateInvocation options)
		{
			using (var identity = WindowsIdentity.GetCurrent())
			using (var mutex = new Mutex(false, @"Global\com.anjiu.acl.Setup." + identity.User.Value))
			{
				bool acquired;
				try { acquired = mutex.WaitOne(0); }
				catch (AbandonedMutexException) { acquired = true; }
				if (!acquired)
					throw new InvalidOperationException("Another ACL installation or update is running.");
				try { ApplyRegisteredHotfix(options, identity.User); }
				finally { mutex.ReleaseMutex(); }
			}
		}

		private void ApplyRegisteredHotfix(UpdateInvocation options, SecurityIdentifier user)
		{
			var installed = FindInstallation(true);
			if (installed == null)
				throw new InvalidOperationException("No registered ACL installation was found.");

			EnsureDirectoryChain(installed.Directory);
			var executable = Path.Combine(installed.Directory, AppFileName);
			CheckInstallFile(executable, false);
			CheckInstallFile(Path.Combine(installed.Directory, UninstallerFileName), true);
			var transaction = new HotfixTransaction(installed.Directory);
			var targetHash = ReadHash(AppHashResource);
			var timer = Stopwatch.StartNew();
			while (IsLauncherRunning(user))
			{
				if (timer.Elapsed >= TimeSpan.FromSeconds(20))
					throw new TimeoutException("ACL did not exit. Close ACL and retry the update.");
				Thread.Sleep(150);
			}

			var current = FindInstallation(true);
			if (current == null || !SameInstallation(installed, current))
				throw new InvalidOperationException("The ACL registration changed while waiting to update.");

			transaction.Recover((previous, next) => WriteHotfixVersion(installed.Directory, previous, next));
			current = FindInstallation();
			if (current == null || !SamePath(installed.Directory, current.Directory))
				throw new InvalidOperationException("The ACL registration changed before updating.");

			CheckInstallFile(executable, true);
			var productVersion = FileVersionInfo.GetVersionInfo(executable).ProductVersion;
			if (!String.Equals(productVersion, current.Version, StringComparison.Ordinal))
				throw new InvalidOperationException("The installed ACL binary version does not match its registration.");

			if (String.Equals(current.Version, TargetVersion, StringComparison.Ordinal))
			{
				VerifyInstallation(current.Directory, targetHash, current);
				HotfixProgram.Record("already-installed " + TargetVersion);
			}
			else
			{
				if (!IsSupportedHotfixSource(current.Version))
					throw new InvalidOperationException("This patch does not apply to the installed version of ACL.");
				using (var payload = OpenResource("AclHotfix.Payload"))
					transaction.Apply(current.Version, TargetVersion, targetHash, payload,
						(previous, next) => WriteHotfixVersion(current.Directory, previous, next),
						() =>
						{
							EnsureNotRunning(user);
							if (!SameInstallation(current, FindInstallation()))
								throw new InvalidOperationException("The ACL registration changed before replacing the executable.");
						});
				HotfixProgram.Record("applied " + TargetVersion);
			}

			if (options.Restart)
			{
				EnsureNotRunning(user);
				VerifyInstallation(current.Directory, targetHash, FindInstallation());
				using (var verified = File.OpenRead(executable))
				{
					VerifyHash(verified, targetHash, "The updated ACL hash does not match.");
					using (var process = Process.Start(new ProcessStartInfo(executable)
					{
						UseShellExecute = false,
						WorkingDirectory = current.Directory,
						Arguments = UpdateInvocation.FormatArguments(options.Arguments)
					}))
					{
						if (process == null)
							throw new InvalidOperationException("Could not restart the updated ACL.");
					}
				}
				HotfixProgram.Record("restarted " + TargetVersion);
			}
		}

		private static bool IsSupportedHotfixSource(string installedVersion)
		{
			string baseVersion;
			using (var reader = new StreamReader(OpenResource("AclHotfix.BaseVersion"), Encoding.ASCII))
				baseVersion = reader.ReadToEnd().Trim();

			var target = TargetVersion.Split('-');
			Version stable;
			var targetCore = Version.Parse(target[0]);
			if (target.Length != 2 || !Version.TryParse(baseVersion, out stable)
				|| stable.Major != targetCore.Major || stable.Minor != targetCore.Minor
				|| stable.Build != targetCore.Build - 1 || stable.Revision != -1)
				throw new InvalidOperationException("The patch version metadata is invalid.");

			if (String.Equals(baseVersion, installedVersion, StringComparison.Ordinal))
				return true;

			var source = installedVersion.Split('-');
			ulong installedSequence;
			ulong targetSequence;
			return source.Length == 2 && source[0] == target[0]
				&& TryReadHotfixSequence(source[1], out installedSequence)
				&& TryReadHotfixSequence(target[1], out targetSequence)
				&& installedSequence < targetSequence;
		}

		private static void WriteHotfixVersion(string directory, string previous, string next)
		{
			foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
			{
				var install = ReadInstallation(view);
				if (install == null && view == RegistryView.Registry32)
					continue;
				if (install == null || !SamePath(install.Directory, directory)
					|| (install.Version != previous && install.Version != next))
					throw new InvalidOperationException("ACL registration changed during the patch transaction.");
				using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
				using (var registration = root.OpenSubKey(UninstallKey, true))
				{
					if (registration == null || !SamePath(directory, RegisteredDirectory(RegistryString(registration, "InstallLocation"))))
						throw new InvalidOperationException("The ACL installation registration is no longer available.");
					var registered = RegistryString(registration, "DisplayVersion");
					if (registered != previous && registered != next)
						throw new InvalidOperationException("The installed ACL version changed during the patch transaction.");
					if (registered != next)
						registration.SetValue("DisplayVersion", next, RegistryValueKind.String);
					registration.Flush();
				}
			}
			var primary = ReadInstallation(RegistryView.Registry64);
			var secondary = ReadInstallation(RegistryView.Registry32);
			if (primary == null || !SamePath(directory, primary.Directory) || primary.Version != next
				|| (secondary != null && !SameInstallation(primary, secondary)))
				throw new InvalidOperationException("Could not verify the new ACL version in the registry.");
		}
	}
}
