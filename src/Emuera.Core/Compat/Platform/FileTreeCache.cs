// EraFlow modification: persistent file tree index for the game directory.
//
// Android /sdcard (FUSE) ではディレクトリ列挙 1 回が 10ms 以上かかる一方、
// ディレクトリの mtime を stat するのは 0.02ms 程度。大型ゲームの ENUMFILES は
// 読込時に数千回の列挙を行うため、ゲームの主要フォルダ (resources / ERB / CSV / dat …)
// のファイル名一覧をゲームフォルダ直下の eraflow-ftree.bin に保存しておき、
// 起動時は mtime ツリーを検証するだけにする。
// ゲームフォルダに置くことでフォルダ名変更・移動・バージョン更新でもインデックスが
// そのまま追随する。sav や readme など無関係なフォルダは対象外。
// 変更があったディレクトリだけ一列挙し直すため、追加・削除・リネームも取りこぼさない。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Text;
using SFile = System.IO.File;
using SDir = System.IO.Directory;

namespace MinorShift.Emuera.Compat;

public static class FileTreeCache
{
	const string Magic = "ERAFLOW-FTREE-1";
	const string IndexFileName = "eraflow-ftree.bin";
	const int MaxDepth = 64;
	// ENUMFILES が参照する可能性のあるゲーム主要フォルダのみを対象にする。
	static readonly string[] IndexRoots = ["resources", "erb", "csv", "dat", "sound", "font", "erb_editfile", "csv_editfile"];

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
	// f2fs 等では削除でディレクトリの mtime が変わらないため、同じマウント上では
	// エントリ数も確認する。Android /sdcard の FUSE は mtime が正しいため不要。
	static readonly string probeMount = MountPointOf(Path.GetTempPath());
	static readonly bool mtimeUnreliableOnProbeFs = DetectMtimeOnDelete();

	static bool CheckEntryCount(string dir)
		=> mtimeUnreliableOnProbeFs && string.Equals(MountPointOf(dir), probeMount, StringComparison.Ordinal);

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
			foreach (var entry in SDir.EnumerateFileSystemEntries(dir, "*", EntryOptions))
			{
				if (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)
					&& string.Equals(Path.GetFileName(entry), IndexFileName, StringComparison.OrdinalIgnoreCase))
					continue;
				n++;
			}
			return n;
		}
		catch { return -1; }
	}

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

	/// <summary>ゲーム直下の、インデックス対象外のフォルダか。</summary>
	public static bool IsExcludedTopDir(string dir)
	{
		if (root == null || string.IsNullOrEmpty(dir)) return false;
		string r = root.TrimEnd(Path.DirectorySeparatorChar);
		if (!dir.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return false;
		string rest = dir[r.Length..].TrimStart(Path.DirectorySeparatorChar);
		if (rest.Length == 0 || rest.IndexOfAny(['/', '\\']) >= 0) return false;
		foreach (var t in IndexRoots)
			if (string.Equals(rest, t, StringComparison.OrdinalIgnoreCase))
				return false;
		return true;
	}

	static string CacheFile(string rootDir) => Path.Combine(rootDir, IndexFileName);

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
			{
				if (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase)
					&& string.Equals(e.Name, IndexFileName, StringComparison.OrdinalIgnoreCase))
					continue;
				list.Add(e);
			}
			return true;
		}
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
	}

	static Node ScanDir(string name, string path, long ticks, int depth = 0)
	{
		var node = new Node { Name = name, Mtime = ticks };
		var entries = new List<RawEntry>();
		Enumerate(path, entries);
		var files = new List<string>();
		var dirs = new List<Node>();
		foreach (var e in entries)
		{
			if (e.IsDir)
			{
				if (depth < MaxDepth)
					dirs.Add(ScanDir(e.Name, e.FullPath, GetMtime(e.FullPath), depth + 1));
			}
			else
				files.Add(e.Name);
		}
		node.Files = files.ToArray();
		node.Dirs = dirs.ToArray();
		return node;
	}

	/// <summary>ゲームの主要フォルダだけをスキャンした 루트 노드를作る。</summary>
	static Node ScanGameRoot()
	{
		var node = new Node { Name = "", Mtime = GetMtime(root) };
		var files = new List<string>();
		var dirs = new List<Node>();
		if (SDir.Exists(root))
		{
			var entries = new List<RawEntry>();
			if (Enumerate(root, entries))
			{
				foreach (var e in entries)
				{
					// ルート直下のファイルは対象 (ENUMFILES("", "*") 等で参照される)。
					if (!e.IsDir) { files.Add(e.Name); continue; }
					bool target = false;
					foreach (var t in IndexRoots)
						if (string.Equals(e.Name, t, StringComparison.OrdinalIgnoreCase)) { target = true; break; }
					if (target)
						dirs.Add(ScanDir(e.Name, e.FullPath, GetMtime(e.FullPath), 1));
				}
			}
		}
		node.Files = files.ToArray();
		node.Dirs = dirs.ToArray();
		return node;
	}

	/// <summary>
	/// dir 直下のファイル名 (フルパス) とサブディレクトリ名 (フルパス) を返す。
	/// 対象外のディレクトリ、または検証不能な場合は false を返して呼び出し側へ委ねる。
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
			long m = GetMtime(dir);
			bool stale = m <= 0 || m != node.Mtime
				|| (CheckEntryCount(dir) && EntryCount(dir) != node.Files.Length + node.Dirs.Length);
			if (stale)
			{
				// ルート自体は UpdateRoot で扱う (主要フォルダの追加を検出する)。
				if (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
					UpdateRoot();
				else if (!Refresh(dir, node, m > 0 ? m : GetMtime(dir)))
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

	static void UpdateRoot()
	{
		tree = ScanGameRoot();
		nodeByDir.Clear();
		Register(tree, root);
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
			string file = CacheFile(root);
			Node cached = null;
			try { cached = Load(file); } catch { cached = null; }
			bool needSave;
			if (cached != null && Validate(cached))
			{
				tree = cached;
				needSave = false;
			}
			else
			{
				tree = ScanGameRoot();
				needSave = true;
			}
			nodeByDir.Clear();
			Register(tree, root);
			if (needSave)
			{
				try { Save(file, root, tree); } catch { }
				// Save がゲームルートの mtime を変えるため、以降の検証基準を更新する。
				tree.Mtime = GetMtime(root);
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

	static bool Validate(Node node)
	{
		// ゲームルートの mtime はインデックスファイル自身的な書き込みで変わるため
		// 比較しない。主要フォルダの集合と各サブツリーの mtime で判定する。
		var entries = new List<RawEntry>();
		if (!Enumerate(root, entries))
			return false;
		// 主要フォルダの追加・削除・名前変更を検出する (f2fs でルート mtime が
		// 変わらない場合もあるため、実在する対象フォルダ名と件数を突き合わせる)。
		var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		int targetCount = 0;
		foreach (var e in entries)
		{
			if (!e.IsDir) continue;
			foreach (var t in IndexRoots)
				if (string.Equals(e.Name, t, StringComparison.OrdinalIgnoreCase)) { current.Add(e.Name); targetCount++; break; }
		}
		if (targetCount != node.Dirs.Length)
			return false;
		foreach (var d in node.Dirs)
			if (!current.Contains(d.Name))
				return false;
		foreach (var child in node.Dirs)
		{
			string childPath = root + Path.DirectorySeparatorChar + child.Name;
			if (!ValidateTree(child, childPath, 0))
				return false;
		}
		return true;
	}

	static bool ValidateTree(Node node, string path, int depth)
	{
		if (depth > MaxDepth || node.Mtime != GetMtime(path))
			return false;
		if (CheckEntryCount(path) && EntryCount(path) != node.Files.Length + node.Dirs.Length)
			return false;
		for (int i = 0; i < node.Dirs.Length; i++)
		{
			var child = node.Dirs[i];
			if (!ValidateTree(child, path + Path.DirectorySeparatorChar + child.Name, depth + 1))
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
		string dir = Path.GetDirectoryName(file)!;
		string tmp = Path.Combine(dir, Path.GetFileName(file) + "." + Environment.ProcessId + ".tmp");
		try
		{
			using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
			using (var bw = new BinaryWriter(fs, Encoding.UTF8, false))
			{
				bw.Write(Magic);
				WriteNode(bw, tree);
			}
			SFile.Move(tmp, file, true);
		}
		finally
		{
			try { if (SFile.Exists(tmp)) SFile.Delete(tmp); } catch { }
		}
	}

	static Node Load(string file)
	{
		if (!SFile.Exists(file))
			return null;
		try
		{
			using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var br = new BinaryReader(fs, Encoding.UTF8, false);
			if (br.ReadString() != Magic)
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
