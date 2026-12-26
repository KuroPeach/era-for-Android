// EraFlow modification: cache the list of resource CSV files.
//
// AppContents.LoadContents は起動時に resources 配下を再帰列挙して *.csv を探す。
// Android の /sdcard では 20 万エントリ / 3000 フォルダの走査に 30 秒以上かかるが、
// 実際に見つかる CSV は数本しかない。ディレクトリごとの mtime を保存しておき、
// 次回起動時は既知のディレクトリの mtime だけを stat して、変わっていないなら
// 前回の CSV 一覧を再利用する。変更があったディレクトリだけ読み直すので、
// CSV の追加・削除・フォルダ移動も取りこぼさない。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using SFile = System.IO.File;
using SDir = System.IO.Directory;

namespace MinorShift.Emuera.Compat;

public static class ResourceCsvCache
{
	const string Magic = "ERAFLOW-RESCSV-1";
	const string Pattern = "*.csv";

	static readonly EnumerationOptions TopOptions = new()
	{
		RecurseSubdirectories = false,
		MatchCasing = MatchCasing.CaseInsensitive,
		AttributesToSkip = 0,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
	};

	sealed class Node
	{
		public string Name = "";
		public long Ticks;
		public List<string> Csvs = new();
		public List<Node> Dirs = new();
	}

	struct Entry
	{
		public string Name;
		public string FullPath;
		public bool IsDir;
		public long Ticks;
	}

	public static string[] GetCsvFiles(string contentDir)
	{
		if (string.IsNullOrEmpty(contentDir))
			return Array.Empty<string>();
		string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(contentDir));
		if (!SDir.Exists(root))
			return Array.Empty<string>();

		Node tree = null;
		string file = null;
		try
		{
			file = CacheFile(root);
			tree = Load(file, root);
		}
		catch
		{
			tree = null;
		}
		if (tree != null)
		{
			var list = new List<string>();
			try
			{
				if (Validate(tree, root, list))
					return list.ToArray();
			}
			catch
			{
				list.Clear();
			}
		}

		var fresh = ScanDir("", root, GetMtime(root));
		var result = new List<string>();
		Collect(fresh, root, result);
		try
		{
			if (file != null)
				Save(file, root, fresh);
		}
		catch { }
		return result.ToArray();
	}

	static long GetMtime(string dir)
	{
		try { return SDir.GetLastWriteTimeUtc(dir).Ticks; }
		catch { return 0; }
	}

	static bool MatchesCsv(string name)
		=> FileSystemName.MatchesWin32Expression(Pattern.AsSpan(), name.AsSpan(), true);

	static bool Enumerate(string dir, List<Entry> list)
	{
		try
		{
			var fe = new FileSystemEnumerable<Entry>(dir, (ref FileSystemEntry entry) =>
			{
				long ticks = 0;
				if (entry.IsDirectory)
				{
					try { ticks = entry.LastWriteTimeUtc.UtcTicks; }
					catch { ticks = 0; }
				}
				return new Entry
				{
					Name = entry.FileName.ToString(),
					FullPath = entry.ToFullPath(),
					IsDir = entry.IsDirectory,
					Ticks = ticks,
				};
			}, TopOptions);
			foreach (var e in fe)
				list.Add(e);
			return true;
		}
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
	}

	static Node ScanDir(string name, string path, long ticks)
	{
		var node = new Node { Name = name, Ticks = ticks };
		var entries = new List<Entry>();
		Enumerate(path, entries);
		foreach (var e in entries)
		{
			if (e.IsDir)
				node.Dirs.Add(ScanDir(e.Name, e.FullPath, e.Ticks));
			else if (MatchesCsv(e.Name))
				node.Csvs.Add(e.Name);
		}
		return node;
	}

	static void Collect(Node node, string path, List<string> csvs)
	{
		foreach (var c in node.Csvs)
		{
			string full = Path.Combine(path, c);
			if (SFile.Exists(full))
				csvs.Add(full);
		}
		foreach (var d in node.Dirs)
			Collect(d, Path.Combine(path, d.Name), csvs);
	}

	// 既知のツリーを検証する。mtime が変わったディレクトリだけ列挙し直し、
	// 新規ディレクトリは再帰走査、消えたディレクトリは落とす。
	static bool Validate(Node node, string path, List<string> csvs)
	{
		long ticks = GetMtime(path);
		if (ticks <= 0)
			return false;
		if (ticks == node.Ticks)
		{
			foreach (var c in node.Csvs)
			{
				string full = Path.Combine(path, c);
				if (!SFile.Exists(full))
					return false;
				csvs.Add(full);
			}
			foreach (var child in node.Dirs)
			{
				if (!Validate(child, Path.Combine(path, child.Name), csvs))
					return false;
			}
			return true;
		}

		var entries = new List<Entry>();
		if (!Enumerate(path, entries))
			return false;
		var oldDirs = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
		foreach (var d in node.Dirs)
			oldDirs[d.Name] = d;
		var newCsvs = new List<string>();
		var newDirs = new List<Node>();
		foreach (var e in entries)
		{
			if (e.IsDir)
			{
				if (oldDirs.TryGetValue(e.Name, out var child))
					newDirs.Add(child);
				else
					newDirs.Add(ScanDir(e.Name, e.FullPath, e.Ticks));
			}
			else if (MatchesCsv(e.Name))
				newCsvs.Add(e.Name);
		}
		node.Ticks = ticks;
		node.Csvs = newCsvs;
		node.Dirs = newDirs;

		foreach (var c in newCsvs)
		{
			string full = Path.Combine(path, c);
			if (!SFile.Exists(full))
				return false;
		}
		foreach (var child in newDirs)
		{
			if (!Validate(child, Path.Combine(path, child.Name), csvs))
				return false;
		}
		foreach (var c in newCsvs)
			csvs.Add(Path.Combine(path, c));
		return true;
	}

	static string CacheFile(string root)
	{
		string dir = Environment.GetEnvironmentVariable("ANDEMUERA_CACHE_DIR");
		if (string.IsNullOrWhiteSpace(dir))
			dir = Path.Combine(Path.GetTempPath(), "eraflow-cache");
		SDir.CreateDirectory(dir);
		byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(root));
		return Path.Combine(dir, "rescsv-" + Convert.ToHexString(hash, 0, 12) + ".bin");
	}

	static void WriteNode(BinaryWriter bw, Node node)
	{
		bw.Write(node.Name);
		bw.Write(node.Ticks);
		bw.Write(node.Csvs.Count);
		foreach (var c in node.Csvs)
			bw.Write(c);
		bw.Write(node.Dirs.Count);
		foreach (var d in node.Dirs)
			WriteNode(bw, d);
	}

	static Node ReadNode(BinaryReader br, int depth)
	{
		if (depth > 64)
			throw new InvalidDataException();
		var node = new Node { Name = br.ReadString(), Ticks = br.ReadInt64() };
		int csvCount = br.ReadInt32();
		if (csvCount < 0 || csvCount > 1_000_000)
			throw new InvalidDataException();
		for (int i = 0; i < csvCount; i++)
			node.Csvs.Add(br.ReadString());
		int dirCount = br.ReadInt32();
		if (dirCount < 0 || dirCount > 1_000_000)
			throw new InvalidDataException();
		for (int i = 0; i < dirCount; i++)
			node.Dirs.Add(ReadNode(br, depth + 1));
		return node;
	}

	static void Save(string file, string root, Node tree)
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
				bw.Write(root);
				WriteNode(bw, tree);
			}
			SFile.Move(tmp, file, true);
		}
		finally
		{
			try { if (SFile.Exists(tmp)) SFile.Delete(tmp); } catch { }
		}
	}

	static Node Load(string file, string root)
	{
		if (!SFile.Exists(file))
			return null;
		try
		{
			using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
			using var br = new BinaryReader(fs, Encoding.UTF8, false);
			if (br.ReadString() != Magic)
				return null;
			if (br.ReadString() != root)
				return null;
			var node = ReadNode(br, 0);
			if (node.Name.Length != 0)
				return null;
			return node;
		}
		catch
		{
			return null;
		}
	}
}
