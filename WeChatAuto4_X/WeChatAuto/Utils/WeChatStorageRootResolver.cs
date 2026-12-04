using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using WeAutoCommon.Configs;
using WeChatAuto.Models;

namespace WeChatAuto.Utils
{
    /// <summary>
    /// 自动识别微信「存储位置」。
    /// <para>优先级：显式配置 → 进程内缓存 → wechatkey.dat → 注册表 / 常见目录 → 轻量磁盘扫描。
    /// 找到后写回配置和 wechatkey.dat，后续启动不再扫描。</para>
    /// </summary>
    internal static class WeChatStorageRootResolver
    {
        public static string Resolve(WeChatConfig config, string wxid = null, Action<string> warn = null)
        {
            if (config == null)
                return string.Empty;

            var configured = WeChatStorageRootStore.Normalize(config.WeChatStorageRoot);
            if (configured.Length > 0 && IsValidStorageRoot(configured, wxid))
                return Commit(config, configured, warn);

            if (!string.IsNullOrWhiteSpace(WeChatStorageRootStore.Current) &&
                IsValidStorageRoot(WeChatStorageRootStore.Current, wxid))
                return Commit(config, WeChatStorageRootStore.Current, warn);

            if (WeChatStorageRootStore.TryReadFromKeyFile(out var cached) &&
                IsValidStorageRoot(cached, wxid))
                return Commit(config, cached, warn);

            foreach (var candidate in EnumerateCandidates(wxid))
            {
                var normalized = WeChatStorageRootStore.Normalize(candidate);
                if (normalized.Length == 0)
                    continue;
                if (IsValidStorageRoot(normalized, wxid))
                    return Commit(config, normalized, warn);
            }

            return string.Empty;
        }

        private static string Commit(WeChatConfig config, string root, Action<string> warn)
        {
            WeChatStorageRootStore.Set(root);
            config.WeChatStorageRoot = root;
            WeChatStorageRootStore.PersistToKeyFile(root, warn);
            return root;
        }

        private static IEnumerable<string> EnumerateCandidates(string wxid)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in FromKeyFileDbStorage())
                if (seen.Add(root)) yield return root;

            foreach (var root in FromRegistry())
                if (seen.Add(root)) yield return root;

            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            var defaults = new[]
            {
                Path.Combine(documents, "xwechat_files"),
                Path.Combine(documents, "WeChat Files"),
                Path.Combine(profile, "xwechat_files"),
                Path.Combine(localAppData, "Tencent", "xwechat"),
                @"C:\xwechat_files",
                @"D:\xwechat_files",
                @"E:\xwechat_files"
            };

            foreach (var root in defaults)
                if (seen.Add(root)) yield return root;

            // 微信允许把存储位置放到任意目录，例如 D:\Downloads\wechat\xwechat_files。
            // 从固定盘的浅层目录反推 db_storage 的父级，作为兜底。
            foreach (var root in FindFromDriveScan())
                if (seen.Add(root)) yield return root;

            if (!string.IsNullOrWhiteSpace(wxid))
            {
                foreach (var root in defaults)
                {
                    var withWxid = Path.Combine(root, wxid);
                    if (seen.Add(withWxid)) yield return withWxid;
                }
            }

            // 最后才做浅层扫描：只看候选根目录下的直接子目录 / 二级子目录，不遍历整块盘。
            foreach (var root in defaults.Where(Directory.Exists))
            {
                IEnumerable<string> dirs;
                try { dirs = Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly); }
                catch { continue; }

                foreach (var dir in dirs)
                    if (seen.Add(dir)) yield return dir;
            }
        }

        private static List<string> FindFromDriveScan()
        {
            var result = new List<string>();
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Windows", "Program Files", "Program Files (x86)", "ProgramData",
                "$Recycle.Bin", "System Volume Information", "Recovery",
                "AppData", "node_modules", ".git", ".vs", "bin", "obj"
            };
            const int maxDepth = 6;
            const int maxVisited = 20000;

            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            {
                var queue = new Queue<(string Path, int Depth)>();
                queue.Enqueue((drive.RootDirectory.FullName, 0));
                var visited = 0;

                while (queue.Count > 0 && visited < maxVisited && result.Count < 20)
                {
                    var current = queue.Dequeue();
                    visited++;

                    string[] dirs;
                    try { dirs = Directory.GetDirectories(current.Path); }
                    catch { continue; }

                    foreach (var dir in dirs)
                    {
                        var name = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(name) || skip.Contains(name))
                            continue;

                        if (string.Equals(name, "db_storage", StringComparison.OrdinalIgnoreCase))
                        {
                            var info = new DirectoryInfo(dir);
                            if (info.Parent?.Parent != null)
                                result.Add(info.Parent.Parent.FullName);
                            continue;
                        }

                        if (current.Depth < maxDepth)
                            queue.Enqueue((dir, current.Depth + 1));
                    }
                }
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<string> FromKeyFileDbStorage()
        {
            var result = new List<string>();
            try
            {
                var entries = WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile);
                foreach (var entry in entries)
                {
                    var db = WeChatStorageRootStore.Normalize(entry?.DbStorage);
                    if (db.Length == 0)
                        continue;

                    var dir = new DirectoryInfo(db);
                    if (!string.Equals(dir.Name, "db_storage", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (dir.Parent?.Parent != null)
                        result.Add(dir.Parent.Parent.FullName);
                }
            }
            catch
            {
                // 缓存损坏时忽略，继续走其它候选。
            }
            return result;
        }

        private static IEnumerable<string> FromRegistry()
        {
            foreach (var keyPath in new[]
            {
                @"Software\Tencent\WeChat",
                @"Software\Tencent\Weixin",
                @"Software\Tencent\WeChatStore"
            })
            {
                using var key = Registry.CurrentUser.OpenSubKey(keyPath);
                if (key == null)
                    continue;

                foreach (var name in new[] { "FileSavePath", "StoragePath", "UserDataPath", "InstallPath" })
                {
                    var value = key.GetValue(name) as string;
                    if (string.IsNullOrWhiteSpace(value))
                        continue;
                    yield return value;
                    if (name == "InstallPath")
                        yield return Path.Combine(value, "xwechat_files");
                }
            }
        }

        private static bool IsValidStorageRoot(string root, string wxid)
        {
            if (!Directory.Exists(root))
                return false;

            var roots = new List<string> { root };
            if (!string.IsNullOrWhiteSpace(wxid))
            {
                roots.Insert(0, Path.Combine(root, wxid));
            }
            else
            {
                // xwechat_files 通常按 wxid 分目录；未指定 wxid 时也要检查一级子目录。
                try
                {
                    roots.AddRange(Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly));
                }
                catch
                {
                    // 无权限子目录忽略。
                }
            }

            foreach (var candidate in roots)
            {
                var dbStorage = Path.Combine(candidate, "db_storage");
                if (!Directory.Exists(dbStorage))
                    continue;

                if (File.Exists(Path.Combine(dbStorage, "contact", "contact.db")) ||
                    File.Exists(Path.Combine(dbStorage, "sns", "sns.db")) ||
                    File.Exists(Path.Combine(dbStorage, "message", "message_0.db")) ||
                    Directory.GetFiles(dbStorage, "message_*.db", SearchOption.AllDirectories).Length > 0)
                    return true;
            }
            return false;
        }
    }
}
