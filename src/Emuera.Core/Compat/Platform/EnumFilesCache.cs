// EraFlow modification: ENUMFILES の結果をディレクトリの mtime 付きでキャッシュする。
//
// 読込直後 (SYSTEM_LOADEND) に同じフォルダ・同じパターンの ENUMFILES が繰り返し
// 呼ばれることがあるため、列挙結果をディレクトリの更新時刻とともに保持する。
// 増減があればそのディレクトリの mtime が変わる (Android の FUSE で確認済み) 。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using F = System.IO.File;
using SDir = System.IO.Directory;

namespace MinorShift.Emuera.Compat;

public static class EnumFilesCache
{
	const int MaxEntries = 1024;

	sealed class Entry
	{
		public string[] Files;
		public (string Dir, long Ticks)[] Stamps;
	}

	// キーは絶対パスを含む (Ordinal) 。異なるゲームの結果が混ざらない。
	static readonly ConcurrentDictionary<string, Entry> cache = new(StringComparer.Ordinal);
	// 呼び出し側 (Config.CaseInsensitiveTopDirectory) と同じ条件。
	static readonly EnumerationOptions TopOptions = new()
	{
		RecurseSubdirectories = false,
		MatchCasing = MatchCasing.CaseInsensitive,
		MatchType = MatchType.Win32,
		AttributesToSkip = 0,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
	};

	/// <summary>
	/// Directory.EnumerateFiles(dir, pattern, option) と同じ結果を返す。
	/// ルートが無い・読めない場合は呼び出し側と同じ例外を投げる。
	/// </summary>
	public static string[] GetFiles(string dir, string pattern, bool recurse)
	{
		string key = dir + "\0" + pattern + "\0" + (recurse ? "1" : "0");
		if (cache.TryGetValue(key, out var hit) && IsFresh(hit))
			return hit.Files;

		var entry = Scan(dir, pattern, recurse);
		if (entry.Stamps != null)
		{
			if (cache.Count >= MaxEntries)
				cache.Clear();
			cache[key] = entry;
		}
		return entry.Files;
	}

	static bool IsFresh(Entry entry)
	{
		foreach (var (dir, ticks) in entry.Stamps)
			if (Mtime(dir) != ticks)
				return false;
		// 一部のファイルシステムではファイル削除でディレクトリの mtime が
		// 更新されないため、結果に含まれるファイルの存在も確認する。
		foreach (var file in entry.Files)
			if (!F.Exists(file))
				return false;
		return true;
	}

	static long Mtime(string dir)
	{
		try
		{
			if (!SDir.Exists(dir))
				return 0;
			return SDir.GetLastWriteTimeUtc(dir).Ticks;
		}
		catch
		{
			return 0;
		}
	}

	static Entry Scan(string dir, string pattern, bool recurse)
	{
		// 走査中にディレクトリが増減したら捨ててやり直す。2 回続けて変わったら
		// キャッシュせず、そのときの結果だけ返す (キャッシュすると古いまま残る) 。
		for (int attempt = 0; attempt < 2; attempt++)
		{
			var files = new List<string>();
			var stamps = new List<(string, long)>();
			var pending = new Stack<string>();
			pending.Push(dir);
			bool changed = false;
			while (pending.Count > 0)
			{
				string current = pending.Pop();
				long before = Mtime(current);
				if (before <= 0)
				{
					if (current == dir)
						throw new DirectoryNotFoundException(current);
					changed = true;
					break;
				}
				string[] found;
				string[] subdirs;
				try
				{
					found = SDir.GetFiles(current, pattern, TopOptions);
					subdirs = recurse ? SDir.GetDirectories(current, "*", TopOptions) : Array.Empty<string>();
				}
				catch (UnauthorizedAccessException) when (current != dir)
				{
					changed = true;
					break;
				}
				catch (IOException) when (current != dir)
				{
					changed = true;
					break;
				}
				long after = Mtime(current);
				if (after != before || after <= 0)
				{
					changed = true;
					break;
				}
				files.AddRange(found);
				stamps.Add((current, after));
				for (int i = 0; i < subdirs.Length; i++)
					pending.Push(subdirs[i]);
			}
			if (!changed)
			{
				var arr = files.ToArray();
				Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
				return new Entry { Files = arr, Stamps = stamps.ToArray() };
			}
		}

		// 変化が続いている: キャッシュせず、その場で一回だけ数える。
		return new Entry { Files = ScanUncached(dir, pattern, recurse), Stamps = null };
	}

	static string[] ScanUncached(string dir, string pattern, bool recurse)
	{
		var files = new List<string>();
		var pending = new Stack<string>();
		pending.Push(dir);
		bool root = true;
		while (pending.Count > 0)
		{
			string current = pending.Pop();
			try
			{
				files.AddRange(SDir.GetFiles(current, pattern, TopOptions));
				if (recurse)
					foreach (var sub in SDir.GetDirectories(current, "*", TopOptions))
						pending.Push(sub);
			}
			catch (UnauthorizedAccessException) when (!root) { }
			catch (IOException) when (!root) { }
			root = false;
		}
		var arr = files.ToArray();
		Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
		return arr;
	}

	public static void Clear() => cache.Clear();
}
