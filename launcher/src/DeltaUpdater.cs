using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace LauncherConfig
{
	// 2.3 (owner 14.12.2026: "only download what changed, not the whole client every time").
	//
	// Every release has, next to its zip, a small list of files (made by narzedzia/spis_plikow.py): path, size, SHA-256 and
	// where the packed bytes of that file are inside the zip. The launcher compares the list with the files on disk and
	// takes only the missing pieces out of the published zip (HTTP Range). It works from any older version, because the
	// files on disk are checked themselves - no patches between versions are needed.
	//
	// The config gives the SHA-256 of the list and the list gives the SHA-256 of every file, so nothing unverified is installed.
	// When the list is missing or does not belong to the published zip, or the server does not serve pieces,
	// DeltaUnavailableException is thrown before anything is touched and the caller downloads the whole zip as before.
	public static class DeltaUpdater
	{
		public class Request
		{
			public string ListUrl;
			public string ListSha256;
			public string ZipUrl;
			public string ZipSha256;
			// Installed program; must exist
			public string TargetFolder;
			// Temporary folder on the same drive
			public string WorkFolder;
			// Folders in which files unknown to the list are removed; null = the whole TargetFolder
			public string[] OwnedFolders;
			public Func<bool> IsRunning;
			public string RunningMessage;
			public Action<int> Checking;
			public Action<long, long> Downloading;
			public Action Applying;
		}

		public class Result
		{
			public int Written;
			public int Removed;
			public long Downloaded;

			public override string ToString()
			{
				return "zmienione pliki " + Written + ", usunięte " + Removed + ", pobrane " + (Downloaded / 1048576.0).ToString("0.00") + " MB";
			}
		}

		// The update by pieces is not possible; nothing was changed, the whole zip has to be downloaded
		public class DeltaUnavailableException : Exception
		{
			public DeltaUnavailableException(string message, Exception inner = null) : base(message, inner) { }
		}

		public class FileList
		{
			public int format { get; set; }
			public string zipSha256 { get; set; }
			public long zipSize { get; set; }
			public FileItem[] files { get; set; }
			// Folders the zip keeps although they have no files
			public string[] emptyDirs { get; set; }
		}

		public class FileItem
		{
			[JsonProperty("p")] public string Path { get; set; }
			[JsonProperty("s")] public long Size { get; set; }
			[JsonProperty("h")] public string Sha256 { get; set; }
			// Packed bytes inside the zip: position, length, method (0 = stored, 8 = deflate)
			[JsonProperty("o")] public long Offset { get; set; }
			[JsonProperty("c")] public long Packed { get; set; }
			[JsonProperty("m")] public int Method { get; set; }

			[JsonIgnore] public string Target;
			[JsonIgnore] public string Staged;
		}

		public const int SupportedFormat = 1;
		// More than this part of the zip to download = simply take the whole zip
		private const double MaxPart = 0.7;
		private const int Attempts = 4;

		public static bool IsOffered(string listUrl, string listSha256)
		{
			return !string.IsNullOrWhiteSpace(listUrl) && !string.IsNullOrWhiteSpace(listSha256);
		}

		public static Result Run(Request r)
		{
			string root = System.IO.Path.GetFullPath(r.TargetFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
			if (!Directory.Exists(root))
			{
				throw new DeltaUnavailableException("brak zainstalowanego klienta");
			}

			BotManager.TryDeleteDirectory(r.WorkFolder);
			try
			{
				FileList list;
				List<FileItem> changed;
				List<string> extra;
				try
				{
					list = LoadList(r, root);
					changed = FindChanged(list, r.Checking);
					extra = FindExtra(list, root, r.OwnedFolders);

					long bytes = changed.Sum(f => f.Packed);
					if (bytes > list.zipSize * MaxPart)
					{
						throw new DeltaUnavailableException("zmieniło się za dużo plików (" + changed.Count + ")");
					}

					Directory.CreateDirectory(System.IO.Path.Combine(r.WorkFolder, "n"));
					Directory.CreateDirectory(System.IO.Path.Combine(r.WorkFolder, "o"));
					Download(r, list, changed, bytes);
				}
				catch (DeltaUnavailableException)
				{
					throw;
				}
				catch (Exception ex)
				{
					throw new DeltaUnavailableException(ex.GetBaseException().Message, ex);
				}

				r.Applying?.Invoke();
				if (r.IsRunning != null && r.IsRunning())
				{
					throw new IOException(r.RunningMessage);
				}
				Apply(list, changed, extra, root, System.IO.Path.Combine(r.WorkFolder, "o"));
				return new Result { Written = changed.Count, Removed = extra.Count, Downloaded = changed.Sum(f => f.Packed) };
			}
			finally
			{
				BotManager.TryDeleteDirectory(r.WorkFolder);
			}
		}

		// ------------------------------------------------------------ list of files

		private static FileList LoadList(Request r, string root)
		{
			byte[] packed;
			using (WebClient webClient = new WebClient())
			{
				packed = webClient.DownloadData(new Uri(r.ListUrl));
			}
			using (SHA256 sha = NewSha())
			{
				if (!string.Equals(Hex(sha.ComputeHash(packed)), r.ListSha256, StringComparison.OrdinalIgnoreCase))
				{
					throw new DeltaUnavailableException("zła suma spisu plików");
				}
			}

			FileList list;
			using (var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
			using (var reader = new JsonTextReader(new StreamReader(gzip, Encoding.UTF8)))
			{
				list = new JsonSerializer().Deserialize<FileList>(reader);
			}
			if (list == null || list.format != SupportedFormat || list.files == null || list.files.Length == 0)
			{
				throw new DeltaUnavailableException("nieznany format spisu plików");
			}
			// Guards against a config with a new zip and a forgotten old list
			if (!string.Equals(list.zipSha256, r.ZipSha256, StringComparison.OrdinalIgnoreCase))
			{
				throw new DeltaUnavailableException("spis plików nie pasuje do paczki");
			}

			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (FileItem f in list.files)
			{
				f.Target = SafePath(root, f.Path);
				if (!seen.Add(f.Target) || f.Size < 0 || f.Packed < 0 || f.Offset < 0 || f.Offset + f.Packed > list.zipSize
					|| (f.Method != 0 && f.Method != 8) || string.IsNullOrEmpty(f.Sha256))
				{
					throw new DeltaUnavailableException("błędny wpis w spisie plików: " + f.Path);
				}
			}
			return list;
		}

		// Refuses paths that would land outside the program folder
		private static string SafePath(string root, string relative)
		{
			if (string.IsNullOrWhiteSpace(relative) || relative.IndexOf(':') >= 0)
			{
				throw new DeltaUnavailableException("błędna ścieżka w spisie plików: " + relative);
			}
			string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar)));
			if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length == root.Length)
			{
				throw new DeltaUnavailableException("błędna ścieżka w spisie plików: " + relative);
			}
			return full;
		}

		// ------------------------------------------------------------ comparing with the disk

		private static List<FileItem> FindChanged(FileList list, Action<int> progress)
		{
			var changed = new List<FileItem>();
			long total = Math.Max(1, list.files.Sum(f => f.Size));
			long done = 0;
			int lastPercent = -1;
			object sync = new object();

			var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount)) };
			Parallel.ForEach(list.files, options, f =>
			{
				bool same = IsSame(f);
				lock (sync)
				{
					if (!same)
					{
						changed.Add(f);
					}
					done += f.Size;
					int percent = (int)(done * 100 / total);
					if (percent != lastPercent)
					{
						lastPercent = percent;
						progress?.Invoke(percent);
					}
				}
			});
			changed.Sort((a, b) => a.Offset.CompareTo(b.Offset));
			return changed;
		}

		private static bool IsSame(FileItem f)
		{
			try
			{
				var info = new FileInfo(f.Target);
				if (!info.Exists || info.Length != f.Size)
				{
					return false;
				}
				using (SHA256 sha = NewSha())
				using (var stream = new FileStream(f.Target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
				{
					return string.Equals(Hex(sha.ComputeHash(stream)), f.Sha256, StringComparison.OrdinalIgnoreCase);
				}
			}
			catch (Exception)
			{
				// Cannot be read = take the published one
				return false;
			}
		}

		// Files of an older version that the new one no longer has
		private static List<string> FindExtra(FileList list, string root, string[] ownedFolders)
		{
			var known = new HashSet<string>(list.files.Select(f => f.Target), StringComparer.OrdinalIgnoreCase);
			var extra = new List<string>();
			if (ownedFolders == null)
			{
				Collect(new DirectoryInfo(root), known, extra);
			}
			else
			{
				foreach (string name in ownedFolders)
				{
					if (BotManager.IsPlainName(name))
					{
						Collect(new DirectoryInfo(System.IO.Path.Combine(root, name)), known, extra);
					}
				}
			}
			return extra;
		}

		private static void Collect(DirectoryInfo dir, HashSet<string> known, List<string> extra)
		{
			// A link to a folder somewhere else is never followed
			if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
			{
				return;
			}
			foreach (FileInfo file in dir.GetFiles())
			{
				if (!known.Contains(file.FullName))
				{
					extra.Add(file.FullName);
				}
			}
			foreach (DirectoryInfo sub in dir.GetDirectories())
			{
				Collect(sub, known, extra);
			}
		}

		// ------------------------------------------------------------ downloading the pieces

		private static void Download(Request r, FileList list, List<FileItem> changed, long totalBytes)
		{
			for (int i = 0; i < changed.Count; i++)
			{
				changed[i].Staged = System.IO.Path.Combine(r.WorkFolder, "n", i.ToString());
			}

			long finished = 0;
			var clock = Stopwatch.StartNew();
			long lastReport = -1000;
			Action<long, bool> report = (current, force) =>
			{
				if (r.Downloading != null && (force || clock.ElapsedMilliseconds - lastReport >= 60))
				{
					lastReport = clock.ElapsedMilliseconds;
					r.Downloading(Math.Min(finished + current, totalBytes), totalBytes);
				}
			};
			report(0, true);

			// The release link redirects to the storage server; the resolved address is reused until it stops working
			string resolved = null;
			foreach (List<FileItem> group in MakeGroups(changed))
			{
				int next = 0;
				int failures = 0;
				while (next < group.Count)
				{
					int before = next;
					try
					{
						DownloadGroup(resolved ?? r.ZipUrl, list, group, ref next, ref resolved, () => finished, v => finished = v, report);
					}
					catch (DeltaUnavailableException)
					{
						throw;
					}
					catch (Exception ex)
					{
						resolved = null;
						failures = next > before ? 1 : failures + 1;
						if (failures >= Attempts)
						{
							throw new DeltaUnavailableException("pobieranie przerwane: " + ex.GetBaseException().Message, ex);
						}
						Thread.Sleep(500 * failures);
					}
				}
			}
			report(0, true);
		}

		// Files that lie close to each other in the zip are fetched with one request
		private static List<List<FileItem>> MakeGroups(List<FileItem> sorted)
		{
			long gap = 64 * 1024;
			while (true)
			{
				var groups = new List<List<FileItem>>();
				long end = 0;
				foreach (FileItem f in sorted)
				{
					if (groups.Count == 0 || f.Offset - end > gap || f.Offset < end)
					{
						groups.Add(new List<FileItem>());
					}
					groups[groups.Count - 1].Add(f);
					end = f.Offset + f.Packed;
				}
				if (groups.Count <= 120 || gap >= 2 * 1024 * 1024)
				{
					return groups;
				}
				gap *= 2;
			}
		}

		private static void DownloadGroup(string url, FileList list, List<FileItem> group, ref int next, ref string resolved,
			Func<long> getFinished, Action<long> setFinished, Action<long, bool> report)
		{
			// Empty files have no bytes to ask for
			while (next < group.Count && group[next].Packed == 0)
			{
				WriteFile(Stream.Null, group[next]);
				next++;
			}
			if (next >= group.Count)
			{
				return;
			}

			long from = group[next].Offset;
			FileItem last = group[group.Count - 1];
			long to = last.Offset + last.Packed - 1;

			HttpWebRequest request = WebRequest.CreateHttp(url);
			request.AllowAutoRedirect = true;
			request.Timeout = 20000;
			request.ReadWriteTimeout = 30000;
			request.AddRange(from, to);
			using (var response = (HttpWebResponse)request.GetResponse())
			{
				string expected = "bytes " + from + "-" + to + "/" + list.zipSize;
				if (response.StatusCode != HttpStatusCode.PartialContent
					|| !string.Equals(response.Headers[HttpResponseHeader.ContentRange], expected, StringComparison.OrdinalIgnoreCase))
				{
					// Otherwise closing the response would read the whole zip
					request.Abort();
					throw new DeltaUnavailableException("serwer nie podaje fragmentów paczki (" + (int)response.StatusCode + ")");
				}
				resolved = response.ResponseUri.AbsoluteUri;

				using (Stream network = response.GetResponseStream())
				{
					long position = from;
					while (next < group.Count)
					{
						FileItem f = group[next];
						Skip(network, f.Offset - position);
						var slice = new SliceStream(network, f.Packed, read => report(read, false));
						WriteFile(slice, f);
						slice.Drain();
						position = f.Offset + f.Packed;
						setFinished(getFinished() + f.Packed);
						next++;
					}
				}
			}
		}

		// Unpacks one file to the temporary folder and checks it
		private static void WriteFile(Stream packed, FileItem f)
		{
			using (SHA256 sha = NewSha())
			{
				long written = 0;
				using (var output = new FileStream(f.Staged, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
				{
					Stream input = f.Method == 8 && f.Packed > 0 ? new DeflateStream(packed, CompressionMode.Decompress, true) : packed;
					var buffer = new byte[1 << 16];
					int read;
					while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
					{
						written += read;
						if (written > f.Size)
						{
							break;
						}
						sha.TransformBlock(buffer, 0, read, null, 0);
						output.Write(buffer, 0, read);
					}
					sha.TransformFinalBlock(buffer, 0, 0);
				}
				if (written != f.Size || !string.Equals(Hex(sha.Hash), f.Sha256, StringComparison.OrdinalIgnoreCase))
				{
					throw new InvalidDataException("zła suma pliku " + f.Path);
				}
			}
		}

		private static void Skip(Stream stream, long count)
		{
			var buffer = new byte[1 << 14];
			while (count > 0)
			{
				int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
				if (read <= 0)
				{
					throw new EndOfStreamException("połączenie przerwane");
				}
				count -= read;
			}
		}

		// The packed bytes of one file inside a longer answer
		private class SliceStream : Stream
		{
			private readonly Stream inner;
			private readonly long length;
			private readonly Action<long> progress;
			private long position;

			public SliceStream(Stream inner, long length, Action<long> progress)
			{
				this.inner = inner;
				this.length = length;
				this.progress = progress;
			}

			public override int Read(byte[] buffer, int offset, int count)
			{
				int want = (int)Math.Min(count, length - position);
				if (want <= 0)
				{
					return 0;
				}
				int read = inner.Read(buffer, offset, want);
				if (read <= 0)
				{
					throw new EndOfStreamException("połączenie przerwane");
				}
				position += read;
				progress(position);
				return read;
			}

			public void Drain()
			{
				var buffer = new byte[1 << 14];
				while (Read(buffer, 0, buffer.Length) > 0)
				{
				}
			}

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => length;
			public override long Position { get => position; set => throw new NotSupportedException(); }
			public override void Flush() { }
			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
			public override void SetLength(long value) => throw new NotSupportedException();
			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		}

		// ------------------------------------------------------------ putting the files in place

		// Everything is already downloaded and checked here. On any error the previous files come back.
		private static void Apply(FileList list, List<FileItem> changed, List<string> extra, string root, string oldFolder)
		{
			var undo = new Stack<Action>();
			int number = 0;
			string current = null;
			try
			{
				foreach (string path in extra)
				{
					current = path;
					MoveAway(path, System.IO.Path.Combine(oldFolder, (number++).ToString()), undo);
				}
				foreach (string path in extra)
				{
					RemoveEmptyFolders(System.IO.Path.GetDirectoryName(path), root);
				}

				foreach (FileItem f in changed)
				{
					current = f.Target;
					Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f.Target));
					if (File.Exists(f.Target))
					{
						MoveAway(f.Target, System.IO.Path.Combine(oldFolder, (number++).ToString()), undo);
					}
					string target = f.Target;
					Move(f.Staged, target);
					undo.Push(() => File.Delete(target));
				}

				foreach (string dir in list.emptyDirs ?? new string[0])
				{
					current = SafePath(root, dir);
					Directory.CreateDirectory(current);
				}
			}
			catch (Exception ex)
			{
				while (undo.Count > 0)
				{
					try
					{
						undo.Pop()();
					}
					catch (Exception)
					{
						// The next update checks every file again and repairs what is left
					}
				}
				string name = current != null && current.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? current.Substring(root.Length) : current;
				throw new IOException("Nie można podmienić pliku " + name + ".\nZamknij grę i spróbuj ponownie.\n(" + ex.GetBaseException().Message + ")", ex);
			}
		}

		private static void MoveAway(string path, string backup, Stack<Action> undo)
		{
			File.SetAttributes(path, FileAttributes.Normal);
			Move(path, backup);
			undo.Push(() =>
			{
				Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
				File.Move(backup, path);
			});
		}

		// An antivirus may hold a file for a moment
		private static void Move(string source, string target)
		{
			for (int attempt = 1; ; attempt++)
			{
				try
				{
					File.Move(source, target);
					return;
				}
				catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 8)
				{
					Thread.Sleep(250);
				}
			}
		}

		private static void RemoveEmptyFolders(string dir, string root)
		{
			try
			{
				while (dir != null && dir.Length > root.Length - 1 && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
				{
					Directory.Delete(dir);
					dir = System.IO.Path.GetDirectoryName(dir);
				}
			}
			catch (Exception)
			{
				// An empty folder left behind is harmless
			}
		}

		// ------------------------------------------------------------ helpers

		// The system implementation; SHA256.Create() in .NET 4.8 is several times slower
		private static SHA256 NewSha()
		{
			return new SHA256CryptoServiceProvider();
		}

		private static string Hex(byte[] hash)
		{
			return BitConverter.ToString(hash).Replace("-", "");
		}

		// One line per update next to the launcher - to see what happened when a player reports a problem
		public static void Log(string launcherDirectory, string text)
		{
			try
			{
				string path = System.IO.Path.Combine(launcherDirectory, "launcher_update.log");
				if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024)
				{
					File.Delete(path);
				}
				File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine, new UTF8Encoding(false));
			}
			catch (Exception)
			{
			}
		}
	}
}
