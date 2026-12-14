using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace LauncherConfig
{
	// 2.2: OTClient for each server (owner 07.12.2026: small OTC buttons under the XXXOTS and ULTRA tiles,
	// clients hosted as GitHub releases, the launcher downloads and updates them).
	// Data comes from the "otclient" object in that server's config. Without it the button is hidden.
	// OTClient keeps the player's settings in %APPDATA% (its own user dir), so the program folder always ends up
	// exactly as published - no stale modules from an older version are left behind.
	// 2.3: an update downloads only the changed files (DeltaUpdater); the whole archive is the first install and the fallback.
	// XXXBOT is never started with OTClient (OTClient has its own bot).
	public class OtcManager
	{
		private const string OldSuffix = ".old";

		private readonly string launcherDirectory;
		private readonly OtcEntry entry;

		public string Key { get; private set; }

		public OtcManager(string launcherDirectory, string key, OtcEntry entry, string defaultFolder, string defaultExecutable)
		{
			this.launcherDirectory = launcherDirectory;
			this.entry = entry;
			Key = key;
			Folder = Path.Combine(launcherDirectory, BotManager.IsPlainName(entry?.folder) ? entry.folder : defaultFolder);
			ExeName = BotManager.IsPlainName(entry?.executable) ? entry.executable : defaultExecutable;
		}

		public string Folder { get; private set; }
		public string ExeName { get; private set; }
		public string ExePath => Path.Combine(Folder, ExeName);
		private string VersionFile => Path.Combine(launcherDirectory, "launcher_otc_" + Key + ".json");
		private string DownloadPath => Path.Combine(launcherDirectory, "otc-" + Key + "-update.zip");
		private string StagingPath => Path.Combine(launcherDirectory, "otc-" + Key + "-update");

		public bool IsOffered => entry != null
			&& !string.IsNullOrWhiteSpace(entry.version)
			&& !string.IsNullOrWhiteSpace(entry.url)
			&& !string.IsNullOrWhiteSpace(entry.sha256);

		public string LatestVersion => entry?.version;
		public int SizeMb => entry != null ? entry.sizeMb : 0;

		public bool IsInstalled => File.Exists(ExePath) && InstalledVersion != null;

		public string InstalledVersion
		{
			get
			{
				try
				{
					if (File.Exists(VersionFile))
					{
						Installed info = JsonConvert.DeserializeObject<Installed>(File.ReadAllText(VersionFile));
						return string.IsNullOrWhiteSpace(info?.version) ? null : info.version;
					}
				}
				catch (Exception)
				{
				}
				return null;
			}
		}

		public bool UpdateAvailable => IsOffered && IsInstalled && !string.Equals(InstalledVersion, LatestVersion, StringComparison.Ordinal);

		public bool NeedsInstall => IsOffered && (!IsInstalled || UpdateAvailable);

		private class Installed
		{
			public string version { get; set; }
		}

		// ------------------------------------------------------------ running client

		public bool RunningFromOurFolder()
		{
			string ours = Path.GetFullPath(ExePath);
			foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
			{
				try
				{
					string path = BotManager.ImagePath(p.Id);
					// A process whose path cannot be read counts as ours (never replace files under a running client)
					if (path == null || string.Equals(Path.GetFullPath(path), ours, StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
				}
				finally
				{
					p.Dispose();
				}
			}
			return false;
		}

		public void Start()
		{
			Process.Start(new ProcessStartInfo(ExePath) { WorkingDirectory = Folder, UseShellExecute = true });
		}

		// ------------------------------------------------------------ download / update

		// Any failure leaves the installed version as it was.
		public async Task InstallAsync(Action<int> checking, Action<int, long, long> progress, Action verifying)
		{
			if (await TryChangedFilesAsync(checking, progress, verifying))
			{
				return;
			}
			await InstallWholeAsync(progress, verifying);
			DeltaUpdater.Log(launcherDirectory, "OTC " + Key + " " + entry.version + ": cała paczka");
		}

		// Only the files that differ from the published version; false = the whole archive has to be downloaded
		private async Task<bool> TryChangedFilesAsync(Action<int> checking, Action<int, long, long> progress, Action verifying)
		{
			OtcEntry e = entry;
			if (!DeltaUpdater.IsOffered(e.filesUrl, e.filesSha256) || !Directory.Exists(Folder))
			{
				return false;
			}

			try
			{
				DeltaUpdater.Result result = await Task.Run(() => DeltaUpdater.Run(new DeltaUpdater.Request
				{
					ListUrl = e.filesUrl,
					ListSha256 = e.filesSha256,
					ZipUrl = e.url,
					ZipSha256 = e.sha256,
					TargetFolder = Folder,
					WorkFolder = StagingPath,
					OwnedFolders = null,
					IsRunning = RunningFromOurFolder,
					RunningMessage = "OTClient jest uruchomiony. Zamknij go i spróbuj ponownie.",
					Checking = checking,
					Downloading = (received, total) => progress?.Invoke(total > 0 ? (int)(received * 100 / total) : 100, received, total),
					Applying = verifying
				}));
				SaveInstalledVersion(e.version);
				DeltaUpdater.Log(launcherDirectory, "OTC " + Key + " " + e.version + ": " + result);
				return true;
			}
			catch (DeltaUpdater.DeltaUnavailableException ex)
			{
				DeltaUpdater.Log(launcherDirectory, "OTC " + Key + " " + e.version + ": pobieram całość - " + ex.Message);
				return false;
			}
			catch (Exception ex)
			{
				DeltaUpdater.Log(launcherDirectory, "OTC " + Key + " " + e.version + ": błąd - " + ex.Message.Replace("\n", " "));
				throw;
			}
		}

		private void SaveInstalledVersion(string version)
		{
			File.WriteAllText(VersionFile, JsonConvert.SerializeObject(new Installed { version = version }, Formatting.Indented));
		}

		// Downloads the published archive, checks its SHA-256 and swaps the whole program folder
		private async Task InstallWholeAsync(Action<int, long, long> progress, Action verifying)
		{
			BotManager.TryDeleteFile(DownloadPath);
			BotManager.TryDeleteDirectory(StagingPath);
			OtcEntry e = entry;

			try
			{
				using (WebClient webClient = new WebClient())
				{
					if (progress != null)
					{
						webClient.DownloadProgressChanged += (s, a) => progress(a.ProgressPercentage, a.BytesReceived, a.TotalBytesToReceive);
					}
					await webClient.DownloadFileTaskAsync(new Uri(e.url), DownloadPath);
				}

				verifying?.Invoke();
				await Task.Run(() =>
				{
					if (!string.Equals(BotManager.ComputeSha256(DownloadPath), e.sha256, StringComparison.OrdinalIgnoreCase))
					{
						throw new InvalidDataException("Pobrany plik jest uszkodzony (zła suma kontrolna). Spróbuj ponownie.");
					}

					BotManager.ExtractZip(DownloadPath, StagingPath);
					BotManager.TryDeleteFile(DownloadPath);
					string source = FindProgramFolder(StagingPath);
					if (source == null)
					{
						throw new InvalidDataException("W pobranej paczce nie ma " + ExeName + ".");
					}

					if (RunningFromOurFolder())
					{
						throw new IOException("OTClient jest uruchomiony. Zamknij go i spróbuj ponownie.");
					}

					SwapFolder(source, Folder);
					SaveInstalledVersion(e.version);
				});
			}
			finally
			{
				BotManager.TryDeleteFile(DownloadPath);
				BotManager.TryDeleteDirectory(StagingPath);
			}
		}

		// The archive keeps the program in one folder ("XXXOTS-OTClient-1.0/") or directly at its root
		private string FindProgramFolder(string stagingPath)
		{
			if (File.Exists(Path.Combine(stagingPath, ExeName)))
			{
				return stagingPath;
			}
			foreach (string dir in Directory.GetDirectories(stagingPath))
			{
				if (File.Exists(Path.Combine(dir, ExeName)))
				{
					return dir;
				}
			}
			return null;
		}

		// New folder in, old folder out; the old one comes back when the move fails
		private static void SwapFolder(string source, string target)
		{
			string old = target.TrimEnd(Path.DirectorySeparatorChar) + OldSuffix;
			BotManager.TryDeleteDirectory(old);
			if (Directory.Exists(old))
			{
				throw new IOException("Nie można usunąć " + old + ". Zamknij OTClient i spróbuj ponownie.");
			}

			bool hadOld = false;
			if (Directory.Exists(target))
			{
				Directory.Move(target, old);
				hadOld = true;
			}
			try
			{
				Directory.Move(source, target);
			}
			catch (Exception)
			{
				if (hadOld)
				{
					try
					{
						BotManager.TryDeleteDirectory(target);
						Directory.Move(old, target);
					}
					catch (Exception)
					{
					}
				}
				throw;
			}
			BotManager.TryDeleteDirectory(old);
		}
	}
}
