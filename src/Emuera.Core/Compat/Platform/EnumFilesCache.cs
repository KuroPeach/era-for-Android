// EraFlow modification: ENUMFILES の列挙を FileTreeCache (永続ファイルツリー) から行う。
//
// ENUMFILES の引数は毎回異なるパターン・ディレクトリで、従来のキャッシュでは
// 実質ヒットしなかった。ゲームフォルダ全体のファイル名一覧を mtime 付きで
// 保持する FileTreeCache を使い、FUSE 越しの列挙を一切行わずに結果を返す。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using SDir = System.IO.Directory;

namespace MinorShift.Emuera.Compat;

public static class EnumFilesCache
{
	static readonly EnumerationOptions AllOptions = new()
	{
		RecurseSubdirectories = true,
		MatchCasing = MatchCasing.CaseInsensitive,
		MatchType = MatchType.Win32,
		AttributesToSkip = 0,
		IgnoreInaccessible = true,
		ReturnSpecialDirectories = false,
	};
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
	/// ゲームフォルダ内は FileTreeCache から、外側は通常の列挙を使う。
	/// </summary>
	public static string[] GetFiles(string dir, string pattern, bool recurse)
	{
		if (pattern == null || pattern.IndexOfAny(['/', '\\']) >= 0)
			return Fallback(dir, pattern, recurse);

		string translated = (pattern.Length == 0 || pattern == ".")
			? "*"
			: FileSystemName.TranslateWin32Expression(pattern);

		var files = new List<string>();
		var pending = new Stack<string>();
		pending.Push(dir);
		bool root = true;
		while (pending.Count > 0)
		{
			string current = pending.Pop();
			if (FileTreeCache.IsExcludedTopDir(current))
			{
				root = false;
				continue;
			}
			if (FileTreeCache.TryGetEntries(current, out var entries, out var subdirs))
			{
				for (int i = 0; i < entries.Length; i++)
					if (FileSystemName.MatchesWin32Expression(translated.AsSpan(), NameSpan(entries[i]), true))
						files.Add(entries[i]);
				if (recurse)
					for (int i = 0; i < subdirs.Length; i++)
						pending.Push(subdirs[i]);
			}
			else
			{
				try
				{
					files.AddRange(SDir.GetFiles(current, pattern, TopOptions));
					if (recurse)
						foreach (var sub in SDir.GetDirectories(current, "*", TopOptions))
							pending.Push(sub);
				}
				catch (UnauthorizedAccessException) when (!root) { }
				catch (IOException) when (!root) { }
			}
			root = false;
		}
		var arr = files.ToArray();
		Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
		return arr;
	}

	static ReadOnlySpan<char> NameSpan(string path)
	{
		int sep = path.LastIndexOfAny(['/', '\\']);
		return sep < 0 ? path.AsSpan() : path.AsSpan(sep + 1);
	}

	static string[] Fallback(string dir, string pattern, bool recurse)
	{
		var arr = SDir.GetFiles(dir, pattern ?? "*", recurse ? AllOptions : TopOptions);
		Array.Sort(arr, StringComparer.OrdinalIgnoreCase);
		return arr;
	}
}
