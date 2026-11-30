using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AclSetup
{
	internal sealed class HotfixTransaction
	{
		private readonly string directory;
		private readonly string executable;
		private readonly string replacement;
		private readonly string backup;
		private readonly string journal;
		private readonly string draft;

		internal HotfixTransaction(string installedDirectory)
		{
			executable = Path.Combine(installedDirectory, "ACL.exe");
			directory = Path.Combine(installedDirectory, ".acl-hotfix-transaction");
			replacement = Path.Combine(directory, "next.exe");
			backup = Path.Combine(directory, "previous.exe");
			journal = Path.Combine(directory, "pending.txt");
			draft = Path.Combine(directory, "pending.tmp");
		}

		internal void Apply(string originalVersion, string targetVersion, string targetHash,
			Stream compressedPayload, Action<string, string> writeVersion, Action beforeReplace)
		{
			ValidateScratch();
			Directory.CreateDirectory(directory);
			try
			{
				using (var output = CreateFile(replacement))
				using (var input = new GZipStream(compressedPayload, CompressionMode.Decompress, true))
				{
					input.CopyTo(output);
					output.Flush(true);
				}
				VerifyExecutable(replacement, targetVersion, targetHash);
				beforeReplace();
				var originalHash = Fingerprint(executable);
				VerifyExecutable(executable, originalVersion, originalHash);
				WriteJournal(originalVersion, targetVersion, originalHash, targetHash);
				File.Replace(replacement, executable, backup);
				VerifyExecutable(executable, targetVersion, targetHash);
				writeVersion(originalVersion, targetVersion);
				File.Delete(journal);
			}
			catch (Exception failure)
			{
				try { Recover(writeVersion); }
				catch (Exception recovery)
				{
					throw new InvalidOperationException(failure.Message + " Recovery could not complete. Retained "
						+ directory + ": " + recovery.Message, failure);
				}
				throw;
			}
			CleanScratch();
		}

		internal void Recover(Action<string, string> writeVersion)
		{
			ValidateScratch();
			if (File.Exists(journal))
			{
				var record = File.ReadAllLines(journal, Encoding.ASCII);
				if (record.Length != 4 || !IsVersion(record[0]) || !IsVersion(record[1])
					|| !IsHash(record[2]) || !IsHash(record[3]))
					throw new InvalidOperationException("The pending hotfix record is invalid.");

				var actualHash = File.Exists(executable) ? Fingerprint(executable) : null;
				if (!HashEquals(actualHash, record[2]))
				{
					if (actualHash != null && !HashEquals(actualHash, record[3]))
						throw new InvalidOperationException("The ACL executable changed outside the pending patch.");
					VerifyExecutable(backup, record[0], record[2]);
					if (actualHash == null)
						File.Move(backup, executable);
					else
						File.Replace(backup, executable, null);
				}

				VerifyExecutable(executable, record[0], record[2]);
				writeVersion(record[1], record[0]);
				File.Delete(journal);
				HotfixProgram.Record("rolled-back " + record[0]);
			}
			CleanScratch();
		}

		private void WriteJournal(string originalVersion, string targetVersion, string originalHash, string targetHash)
		{
			var data = Encoding.ASCII.GetBytes(String.Join("\n", originalVersion, targetVersion, originalHash, targetHash));
			using (var output = CreateFile(draft))
			{
				output.Write(data, 0, data.Length);
				output.Flush(true);
			}
			File.Move(draft, journal);
		}

		private static FileStream CreateFile(string path)
		{
			return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
				65536, FileOptions.WriteThrough);
		}

		private void ValidateScratch()
		{
			var attributes = Attributes(directory);
			if (!attributes.HasValue)
				return;
			if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
				throw new InvalidOperationException("The hotfix transaction path is not a regular directory.");

			var known = new[] { replacement, backup, journal, draft };
			foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
				if (!known.Contains(entry, StringComparer.OrdinalIgnoreCase) || !IsRegularFile(entry))
					throw new InvalidOperationException("The hotfix transaction directory contains an unexpected file.");
		}

		private void CleanScratch()
		{
			try
			{
				if (!Directory.Exists(directory))
					return;
				File.Delete(replacement);
				File.Delete(backup);
				File.Delete(draft);
				Directory.Delete(directory);
			}
			catch (IOException error) { HotfixProgram.Record("cleanup-pending " + error.Message); }
			catch (UnauthorizedAccessException error) { HotfixProgram.Record("cleanup-pending " + error.Message); }
		}

		private static FileAttributes? Attributes(string path)
		{
			try { return File.GetAttributes(path); }
			catch (FileNotFoundException) { return null; }
			catch (DirectoryNotFoundException) { return null; }
		}

		private static bool IsRegularFile(string path)
		{
			var attributes = Attributes(path);
			return attributes.HasValue && (attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
		}

		private static bool IsVersion(string value)
		{
			return Regex.IsMatch(value, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-hotfix\.[1-9][0-9]*)?\z");
		}

		private static bool IsHash(string value)
		{
			return Regex.IsMatch(value, @"\A[0-9A-Fa-f]{64}\z");
		}

		private static bool HashEquals(string first, string second)
		{
			return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
		}

		private static string Fingerprint(string path)
		{
			if (!IsRegularFile(path))
				throw new InvalidOperationException("A required hotfix file is unavailable: " + path);
			using (var input = File.OpenRead(path))
			using (var sha256 = SHA256.Create())
				return BitConverter.ToString(sha256.ComputeHash(input)).Replace("-", "");
		}

		private static void VerifyExecutable(string path, string version, string hash)
		{
			if (!HashEquals(Fingerprint(path), hash)
				|| !String.Equals(FileVersionInfo.GetVersionInfo(path).ProductVersion, version, StringComparison.Ordinal))
				throw new InvalidOperationException("ACL executable verification failed: " + path);
		}
	}
}
