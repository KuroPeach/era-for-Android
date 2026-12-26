// EraFlow modification: preserve Windows filename semantics on Android.
global using File = MinorShift.Emuera.Compat.CaseFile;
global using Directory = MinorShift.Emuera.Compat.CaseDirectory;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using F = System.IO.File;
using D = System.IO.Directory;

namespace MinorShift.Emuera.Compat;

public static class CasePath
{
    sealed class Snapshot
    {
        public long Mtime;
        public Dictionary<string, string> Entries;
    }
    // ディレクトリごとの一覧キャッシュ。起動時にゲームフォルダ全体を走査すると
    // Android の FUSE 越しでは数万エントリで数十秒かかるため、
    // 実際に Resolve で必要になったディレクトリだけを読む。
    static readonly ConcurrentDictionary<string, Snapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
    static readonly EnumerationOptions topOptions = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
    };

    public static void Index(string root)
    {
        // 以前はここでゲームフォルダ全体を再帰列挙してキャッシュしていた。
        // 一覧は Resolve がディレクトリの mtime を見て必要時に作り直す。
        snapshots.Clear();
    }

    public static string Resolve(string path)
    {
        if (string.IsNullOrEmpty(path) || Path.DirectorySeparatorChar != '/')
            return path;
        path = Path.GetFullPath(path.Replace('\\', '/'));
        if (F.Exists(path) || D.Exists(path))
            return path;
        return ResolveSlow(path);
    }

    static string ResolveSlow(string path)
    {
        string root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
            return path;
        string current = root;
        string[] parts = path[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string next = ResolveChild(current, parts[i]);
            if (next == null)
            {
                var sb = new StringBuilder(current);
                for (int j = i; j < parts.Length; j++)
                {
                    if (sb.Length == 0 || sb[^1] != '/')
                        sb.Append('/');
                    sb.Append(parts[j]);
                }
                return sb.ToString();
            }
            current = next;
        }
        return current;
    }

    static string ResolveChild(string dir, string name)
    {
        long mtime = GetMtime(dir);
        if (mtime <= 0)
            return null;
        if (!snapshots.TryGetValue(dir, out var snap) || snap.Mtime != mtime)
        {
            snap = BuildSnapshot(dir);
            if (snap == null)
                return null;
            snapshots[dir] = snap;
        }
        return snap.Entries.TryGetValue(name, out var found) ? found : null;
    }

    static long GetMtime(string dir)
    {
        try { return System.IO.Directory.GetLastWriteTimeUtc(dir).Ticks; }
        catch { return 0; }
    }

    static Snapshot BuildSnapshot(string dir)
    {
        // 列挙中にディレクトリが変わったら作り直す (mtime 前後比較)
        for (int attempt = 0; attempt < 2; attempt++)
        {
            long before = GetMtime(dir);
            if (before <= 0)
                return null;
            var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var entry in D.EnumerateFileSystemEntries(dir, "*", topOptions))
                {
                    string entryName = Path.GetFileName(entry);
                    if (entryName.Length > 0)
                        entries[entryName] = entry;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            long after = GetMtime(dir);
            if (after == before || after <= 0)
                return new Snapshot { Mtime = before, Entries = entries };
        }
        return null;
    }
}
public static class CaseFile
{
    public static bool Exists(string path){try{return F.Exists(CasePath.Resolve(path));}catch{return false;}}
    public static FileStream Open(string p,FileMode mode)=>F.Open(CasePath.Resolve(p),mode);
    public static FileStream Open(string p,FileMode mode,FileAccess access)=>F.Open(CasePath.Resolve(p),mode,access);
    public static FileStream Open(string p,FileMode mode,FileAccess access,FileShare share)=>F.Open(CasePath.Resolve(p),mode,access,share);
    public static FileStream OpenRead(string p)=>F.OpenRead(CasePath.Resolve(p));
    public static FileStream Create(string p)=>F.Create(CasePath.Resolve(p));
    public static byte[] ReadAllBytes(string p)=>F.ReadAllBytes(CasePath.Resolve(p));
    public static string ReadAllText(string p)=>F.ReadAllText(CasePath.Resolve(p));
    public static string ReadAllText(string p,Encoding e)=>F.ReadAllText(CasePath.Resolve(p),e);
    public static string[] ReadAllLines(string p,Encoding e)=>F.ReadAllLines(CasePath.Resolve(p),e);
    public static string[] ReadAllLines(string p)=>F.ReadAllLines(CasePath.Resolve(p));
    public static IEnumerable<string> ReadLines(string p,Encoding e)=>F.ReadLines(CasePath.Resolve(p),e);
    public static void WriteAllBytes(string p,byte[] data)=>F.WriteAllBytes(CasePath.Resolve(p),data);
    public static void WriteAllText(string p,string data)=>F.WriteAllText(CasePath.Resolve(p),data);
    public static void WriteAllText(string p,string data,Encoding e)=>F.WriteAllText(CasePath.Resolve(p),data,e);
    public static void Delete(string p)=>F.Delete(CasePath.Resolve(p));
    public static void Move(string a,string b)=>F.Move(CasePath.Resolve(a),CasePath.Resolve(b));
    public static DateTime GetLastWriteTime(string p)=>F.GetLastWriteTime(CasePath.Resolve(p));
    public static FileAttributes GetAttributes(string p)=>F.GetAttributes(CasePath.Resolve(p));
}
public static class CaseDirectory
{
    static EnumerationOptions Options(SearchOption s)=>new(){RecurseSubdirectories=s==SearchOption.AllDirectories,MatchCasing=MatchCasing.CaseInsensitive,IgnoreInaccessible=false,AttributesToSkip=0};
    public static bool Exists(string p){try{return D.Exists(CasePath.Resolve(p));}catch{return false;}}
    public static DirectoryInfo CreateDirectory(string p)=>D.CreateDirectory(CasePath.Resolve(p));
    public static void Delete(string p)=>D.Delete(CasePath.Resolve(p));
    public static void Delete(string p,bool recursive)=>D.Delete(CasePath.Resolve(p),recursive);
    public static string GetCurrentDirectory()=>D.GetCurrentDirectory();
    public static string[] GetFiles(string p,string pattern="*",SearchOption s=SearchOption.TopDirectoryOnly)=>D.GetFiles(CasePath.Resolve(p),pattern,Options(s));
    public static string[] GetFiles(string p,string pattern,EnumerationOptions o)=>D.GetFiles(CasePath.Resolve(p),pattern,o);
    public static string[] GetDirectories(string p,string pattern="*",SearchOption s=SearchOption.TopDirectoryOnly)=>D.GetDirectories(CasePath.Resolve(p),pattern,Options(s));
    public static IEnumerable<string> EnumerateFiles(string p,string pattern="*",SearchOption s=SearchOption.TopDirectoryOnly)=>D.EnumerateFiles(CasePath.Resolve(p),pattern,Options(s));
    public static IEnumerable<string> EnumerateFiles(string p,string pattern,EnumerationOptions o)=>D.EnumerateFiles(CasePath.Resolve(p),pattern,o);
    public static IEnumerable<string> EnumerateDirectories(string p,string pattern="*",SearchOption s=SearchOption.TopDirectoryOnly)=>D.EnumerateDirectories(CasePath.Resolve(p),pattern,Options(s));
    public static IEnumerable<string> EnumerateDirectories(string p,string pattern,EnumerationOptions o)=>D.EnumerateDirectories(CasePath.Resolve(p),pattern,o);
}
