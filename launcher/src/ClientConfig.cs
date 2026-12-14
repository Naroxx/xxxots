using System;
using System.IO;
using System.Net.Http;
using Newtonsoft.Json;

namespace LauncherConfig
{
	public class ClientConfig
	{
		// Remote launcher_config.json, the single source of truth for versions and download links
		// (launcher_config.json in the repo root is only a notice for launchers older than 1.2)
		public const string ConfigUrl = "https://raw.githubusercontent.com/Naroxx/xxxots/main/config/launcher.json";
		public const string LocalConfigName = "launcher_config.json";

		public string clientVersion { get; set; }
		public string launcherVersion { get; set; }
		public bool replaceFolders { get; set; }
		public ReplaceFolderName[] replaceFolderName { get; set; }
		public string clientFolder { get; set; }
		public string newClientUrl { get; set; }
		// SHA-256 (hex) of the archive at newClientUrl; the download is rejected when it does not match
		public string clientSha256 { get; set; }
		// 2.3: list of files of that archive (DeltaUpdater); with it an update downloads only the changed files
		public string clientFilesUrl { get; set; }
		public string clientFilesSha256 { get; set; }
		public string clientExecutable { get; set; }
		// Launcher self-update: zip with "XXXOTS Launcher.exe" + dlls, installed when launcherVersion is newer
		public string launcherUrl { get; set; }
		public string launcherSha256 { get; set; }
		// 2.1: XXXBOT offered in the launcher (XXX config only); without botUrl/botSha256/botVersion it is hidden
		public string botVersion { get; set; }
		public string botUrl { get; set; }
		public string botSha256 { get; set; }
		public string botExecutable { get; set; }
		public string botFolder { get; set; }
		public string botPageUrl { get; set; }
		// 2.2: OTClient of this server (each server's own config); without version/url/sha256 the button is hidden
		public OtcEntry otclient { get; set; }

		// Loaded once by SplashScreen and shared with MainWindow
		public static ClientConfig Current { get; private set; }

		// Where the config is read from; "--config=<file>" overrides it for local testing
		public static string ConfigSource { get; set; } = ConfigUrl;

		public static ClientConfig loadFromUrl(string url)
		{
			if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
			{
				return JsonConvert.DeserializeObject<ClientConfig>(File.ReadAllText(url));
			}

			using (HttpClient client = new HttpClient())
			{
				client.Timeout = TimeSpan.FromSeconds(15);
				// Avoid stale cached copies of the config
				client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
				string jsonString = client.GetStringAsync(url).GetAwaiter().GetResult();
				return JsonConvert.DeserializeObject<ClientConfig>(jsonString);
			}
		}

		public static bool TryLoadRemote(out string error)
		{
			try
			{
				ClientConfig config = loadFromUrl(ConfigSource);
				if (config == null || string.IsNullOrEmpty(config.clientVersion) || string.IsNullOrEmpty(config.newClientUrl))
				{
					error = "launcher_config.json is missing clientVersion or newClientUrl.";
					return false;
				}
				Current = config;
				error = null;
				return true;
			}
			catch (Exception ex)
			{
				error = ex.GetBaseException().Message;
				return false;
			}
		}

		// Server data the client caches until CipSoft's server save (10:00 CET), not ours.
		// Removing them before every start makes the client fetch fresh values from login.php.
		private static readonly string[] StaleServerCacheFiles = { "boostedcreature.json", "eventschedule.json" };

		public static void ClearStaleServerCache(string clientDirectory)
		{
			foreach (string name in StaleServerCacheFiles)
			{
				string path = Path.Combine(clientDirectory, "cache", name);
				try
				{
					if (File.Exists(path))
					{
						File.SetAttributes(path, FileAttributes.Normal);
						File.Delete(path);
					}
				}
				catch (Exception)
				{
					// Never block the game start because of a cache file
				}
			}
		}

		// Version of the client installed next to the launcher, or "" when unknown
		public static string GetLocalClientVersion(string directory)
		{
			return GetLocalClientVersion(directory, LocalConfigName);
		}

		// 2.0: each server remembers its installed client in its own file (ServerProfile.LocalConfigName)
		public static string GetLocalClientVersion(string directory, string localConfigName)
		{
			string path = Path.Combine(directory, localConfigName);
			if (!File.Exists(path))
			{
				return "";
			}

			try
			{
				ClientConfig local = JsonConvert.DeserializeObject<ClientConfig>(File.ReadAllText(path));
				return local?.clientVersion ?? "";
			}
			catch (Exception)
			{
				return "";
			}
		}
	}

	public class OtcEntry
	{
		public string version { get; set; }
		public string url { get; set; }
		public string sha256 { get; set; }
		// 2.3: list of files of the archive at url (DeltaUpdater); with it an update downloads only the changed files
		public string filesUrl { get; set; }
		public string filesSha256 { get; set; }
		public string executable { get; set; }
		public string folder { get; set; }
		// Download size shown before the first download (MB), optional
		public int sizeMb { get; set; }
	}

	public class ReplaceFolderName
	{
		public string name { get; set; }
	}
}
