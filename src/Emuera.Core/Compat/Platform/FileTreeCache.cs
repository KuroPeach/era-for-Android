// EraFlow modification: persistent file tree index for the game directory.
//
// Android /sdcard (FUSE) ではディレクトリ列挙 1 回が 10ms 以上かかる一方、
// ディレクトリの mtime を stat するのは 0.02ms 程度。大型ゲームの ENUMFILES は
// 読込時に数千回の列挙を行うため、ゲームフォルダ全体のファイル名一覧を
// ディレクトリ mtime 付きでアプリ_private なキャッシュに保存しておき、
// 起動時は mtime ツリーを検証するだけにする。変更があったディレクトリだけ
// 一列挙し直すため、ファイルの追加・削除・リネームも取りこぼさない。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using SFile = System.IO.File;
using SDir = System.IO.Directory;

namespace MinorShift.Emuera.Compat;

public static class FileTreeCache
{
	const string Magic = "ERAFLOW-FTREE-1";
	const int MaxDepth = 64;

	sealed class Node
	{
		public string Name = "";
		public long Mtime;
		public string[] Files = Array.Empty<string>();
		public Node[] Dirs = Array.Empty<Node>();
	}

	static readonly EnumerationOptions EntryOptions = new()
	{
		RecurseSubdirectories = false,
		MatchCasing = MatchCasing.CaseSensitive,
		MatchType = MatchType.Simple,
		AttributesToSkip = 0,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
	};

	static string root;
	static Node tree;
	static readonly Dictionary<string, Node> nodeByDir = new(StringComparer.Ordinal);
	static bool loaded;
	// 一部のファイルシステム (f2fs 等) では削除でディレクトリの mtime が変わらないため、
	// mtime 一致時もエントリ数だけ確認して取りこぼしを防ぐ。
	// ただし Android /sdcard の FUSE は mtime が正しく更新され、エントリ数確認は
	// 列挙になるため、探测を行ったマウントと同じファイルシステムにだけ適用する。
	static readonly string probeMount = MountPointOf(Path.GetTempPath());
	static readonly bool mtimeUnreliableOnProbeFs = DetectMtimeOnDelete();

	static bool CheckEntryCount(string dir)
		=> mtimeUnreliableOnProbeFs && string.Equals(MountPointOf(dir), probeMount, StringComparison.Ordinal);

	// /proc/mounts から最長一致のマウントポイントを返す (純粋なテキスト処理のみ)。
	static string MountPointOf(string path)
	{
		try
		{
			string full = Path.GetFullPath(path);
			string best = "/";
			foreach (var line in SFile.ReadLines("/proc/mounts"))
			{
				var parts = line.Split(' ');
				if (parts.Length < 2) continue;
				string mp = parts[1].Replace("\\040", " ");
				if (mp.Length > best.Length && full.StartsWith(mp, StringComparison.Ordinal)
					&& (mp.Length == 1 || mp[^1] == '/' || full.Length == mp.Length || full[mp.Length] == '/'))
					best = mp;
			}
			return best;
		}
		catch { return "/"; }
	}

	static bool DetectMtimeOnDelete()
	{
		try
		{
			string probe = Path.Combine(Path.GetTempPath(), "eraflow-ftree-probe-" + Environment.ProcessId);
			SDir.CreateDirectory(probe);
			long before = SDir.GetLastWriteTimeUtc(probe).Ticks;
			string f = Path.Combine(probe, "a");
			SFile.WriteAllText(f, "x");
			SFile.Delete(f);
			long after = SDir.GetLastWriteTimeUtc(probe).Ticks;
			SDir.Delete(probe);
			return before == after;
		}
		catch { return true; }
	}

	static int EntryCount(string dir)
	{
		try
		{
			int n = 0;
			foreach (var _ in SDir.EnumerateFileSystemEntries(dir, "*", EntryOptions))
				n++;
			return n;
		}
		catch { return -1; }
	}

	/// <summary>ゲームフォルダのツリーを読み込み、mtime を検証する。初回は全走査する。</summary>
	public static void Initialize(string gameDir)
	{
		lock (nodeByDir)
		{
			root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameDir));
			tree = null;
			nodeByDir.Clear();
			loaded = false;
		}
	}

	static string CacheFile(string rootDir)
	{
		string dir = Environment.GetEnvironmentVariable("ANDEMUERA_CACHE_DIR");
		if (string.IsNullOrWhiteSpace(dir))
			dir = Path.Combine(Path.GetTempPath(), "eraflow-cache");
		SDir.CreateDirectory(dir);
		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(rootDir));
		return Path.Combine(dir, "ftree-" + Convert.ToHexString(hash, 0, 12) + ".bin");
	}

	static long GetMtime(string dir)
	{
		try
		{
			if (!SDir.Exists(dir))
				return 0;
			return SDir.GetLastWriteTimeUtc(dir).Ticks;
		}
		catch { return 0; }
	}

	sealed class RawEntry
	{
		public string Name;
		public string FullPath;
		public bool IsDir;
	}

	static bool Enumerate(string dir, List<RawEntry> list)
	{
		try
		{
			var fe = new FileSystemEnumerable<RawEntry>(dir, (ref FileSystemEntry entry) =>
				new RawEntry
				{
					Name = entry.FileName.ToString(),
					FullPath = entry.ToFullPath(),
					IsDir = entry.IsDirectory,
				}, EntryOptions);
			foreach (var e in fe)
				list.Add(e);
			return true;
		}
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
	}

	static Node ScanDir(string name, string path, long ticks)
	{
		var node = new Node { Name = name, Mtime = ticks };
		var entries = new List<RawEntry>();
		Enumerate(path, entries);
		var files = new List<string>();
		var dirs = new List<Node>();
		foreach (var e in entries)
		{
			if (e.IsDir)
				dirs.Add(ScanDir(e.Name, e.FullPath, GetMtime(e.FullPath)));
			else
				files.Add(e.Name);
		}
		node.Files = files.ToArray();
		node.Dirs = dirs.ToArray();
		return node;
	}

	/// <summary>
	/// dir 直下のファイル名 (フルパス) とサブディレクトリ名 (フルパス) を返す。
	/// ツリーに無いディレクトリ、または検証不能な場合は null を返して呼び出し側へ委ねる。
	/// </summary>
	public static bool TryGetEntries(string dir, out string[] files, out string[] subdirs)
	{
		files = null;
		subdirs = null;
		EnsureLoaded();
		if (!loaded || tree == null || root == null)
			return false;
		lock (nodeByDir)
		{
			if (!nodeByDir.TryGetValue(dir, out var node))
				return false;
			// 実行中に増減した場合は mtime を見て作り直す
			long m = GetMtime(dir);
			bool stale = m <= 0 || m != node.Mtime
				|| (CheckEntryCount(dir) && EntryCount(dir) != node.Files.Length + node.Dirs.Length);
			if (stale)
			{
				if (!Refresh(dir, node, m > 0 ? m : GetMtime(dir)))
					return false;
			}
			files = new string[node.Files.Length];
			string prefix = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
			for (int i = 0; i < node.Files.Length; i++)
				files[i] = prefix + node.Files[i];
			subdirs = new string[node.Dirs.Length];
			for (int i = 0; i < node.Dirs.Length; i++)
				subdirs[i] = prefix + node.Dirs[i].Name;
			return true;
		}
	}

	static bool Refresh(string dir, Node node, long mtime)
	{
		if (mtime <= 0)
			return false;
		var entries = new List<RawEntry>();
		if (!Enumerate(dir, entries))
			return false;
		var oldDirs = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
		foreach (var d in node.Dirs)
			oldDirs[d.Name] = d;
		var files = new List<string>();
		var dirs = new List<Node>();
		foreach (var e in entries)
		{
			if (e.IsDir)
			{
				if (oldDirs.TryGetValue(e.Name, out var child))
				{
					long cm = GetMtime(e.FullPath);
					if (cm != child.Mtime)
					{
						if (!Refresh(e.FullPath, child, cm))
							continue;
					}
					dirs.Add(child);
				}
				else
					dirs.Add(ScanDir(e.Name, e.FullPath, GetMtime(e.FullPath)));
			}
			else
				files.Add(e.Name);
		}
		node.Files = files.ToArray();
		node.Dirs = dirs.ToArray();
		node.Mtime = mtime;
		Register(node, dir);
		return true;
	}

	static void EnsureLoaded()
	{
		if (loaded)
			return;
		lock (nodeByDir)
		{
			if (loaded)
				return;
			string file = null;
			Node cached = null;
			try
			{
				file = CacheFile(root);
				cached = Load(file, root);
			}
			catch { cached = null; }
			long mtime = GetMtime(root);
			if (cached != null && mtime > 0 && Validate(cached, root, mtime, 0))
				tree = cached;
			else
				tree = mtime > 0 ? ScanDir("", root, mtime) : null;
			if (tree != null)
			{
				Register(tree, root);
				try { if (file != null) Save(file, root, tree); } catch { }
			}
			loaded = true;
		}
	}

	static void Register(Node node, string path)
	{
		nodeByDir[path] = node;
		for (int i = 0; i < node.Dirs.Length; i++)
			Register(node.Dirs[i], path + Path.DirectorySeparatorChar + node.Dirs[i].Name);
	}

	static bool Validate(Node node, string path, long expectedMtime, int depth)
	{
		if (depth > MaxDepth || expectedMtime <= 0 || node.Mtime != expectedMtime)
			return false;
		for (int i = 0; i < node.Dirs.Length; i++)
		{
			var child = node.Dirs[i];
			string childPath = path + Path.DirectorySeparatorChar + child.Name;
			if (!Validate(child, childPath, GetMtime(childPath), depth + 1))
				return false;
		}
		return true;
	}

	static void WriteNode(BinaryWriter bw, Node node)
	{
		bw.Write(node.Name);
		bw.Write(node.Mtime);
		bw.Write(node.Files.Length);
		foreach (var f in node.Files) bw.Write(f);
		bw.Write(node.Dirs.Length);
		foreach (var d in node.Dirs) WriteNode(bw, d);
	}

	static Node ReadNode(BinaryReader br, int depth)
	{
		if (depth > MaxDepth)
			throw new InvalidDataException();
		var node = new Node { Name = br.ReadString(), Mtime = br.ReadInt64() };
		int fc = br.ReadInt32();
		if (fc < 0 || fc > 2_000_000) throw new InvalidDataException();
		node.Files = new string[fc];
		for (int i = 0; i < fc; i++) node.Files[i] = br.ReadString();
		int dc = br.ReadInt32();
		if (dc < 0 || dc > 200_000) throw new InvalidDataException();
		node.Dirs = new Node[dc];
		for (int i = 0; i < dc; i++) node.Dirs[i] = ReadNode(br, depth + 1);
		return node;
	}

	static void Save(string file, string rootDir, Node tree)
	{
		string dir = Path.GetDirectoryName(file);
		SDir.CreateDirectory(dir!);
		string tmp = Path.Combine(dir!, Path.GetFileName(file) + "." + Environment.ProcessId + ".tmp");
		try
		{
			using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
			using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
			{
				bw.Write(Magic);
				bw.Write(rootDir);
				WriteNode(bw, tree);
			}
			SFile.Move(tmp, file, true);
		}
		finally
		{
			try { if (SFile.Exists(tmp)) SFile.Delete(tmp); } catch { }
		}
	}

	static Node Load(string file, string rootDir)
	{
		if (!SFile.Exists(file))
			return null;
		try
		{
			using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var br = new BinaryReader(fs, Encoding.UTF8, false);
			if (br.ReadString() != Magic || br.ReadString() != rootDir)
				return null;
			var node = ReadNode(br, 0);
			if (node.Name.Length != 0)
				return null;
			return node;
		}
		catch { return null; }
	}

	public static void Clear()
	{
		lock (nodeByDir)
		{
			tree = null;
			nodeByDir.Clear();
			loaded = false;
		}
	}
}
