using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WeChatAuto.Models;
using WeChatAuto.Utils;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// 把微信 db_storage 下的 .db/.wal/.shm 以只读方式复制到 staging。
    /// 只复制文件，不写原库；增量轮次按文件大小/修改时间指纹跳过未变化的库。
    /// </summary>
    internal sealed class StagingSnapshotService
    {
        private static readonly Regex MessageDbRegex = new Regex(@"^message_(\d+)\.db$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly Action<string> _warn;
        private readonly string _stateFile;

        public StagingSnapshotService(string stagingDirectory, Action<string> warn = null)
        {
            StagingDirectory = stagingDirectory ?? throw new ArgumentNullException(nameof(stagingDirectory));
            _warn = warn;
            _stateFile = Path.Combine(WeChatLocalPaths.HotSyncStateRoot, SafeName(Path.GetFileName(stagingDirectory)), "staging-files.json");
        }

        public string StagingDirectory { get; }

        public string EnsureSnapshot(WeChatDatabaseInfo accountInfo)
        {
            if (accountInfo == null)
                throw new ArgumentNullException(nameof(accountInfo));

            var sourceRoot = ResolveDbStorage(accountInfo);
            if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
                throw new DirectoryNotFoundException("找不到微信 db_storage 目录：" + (sourceRoot ?? "<空>"));

            Directory.CreateDirectory(StagingDirectory);
            var previous = LoadSignatures();
            var current = new Dictionary<string, FileSignature>(StringComparer.OrdinalIgnoreCase);

            foreach (var source in FindSourceDatabases(sourceRoot))
            {
                var relative = RelativePath(sourceRoot, source);
                var signature = GetSignature(source);

                var wal = source + "-wal";
                var shm = source + "-shm";
                var walSignature = File.Exists(wal) ? GetSignature(wal) : FileSignature.Empty;
                var shmSignature = File.Exists(shm) ? GetSignature(shm) : FileSignature.Empty;

                var all = new FileSignature(
                    signature.Length, signature.UtcTicks,
                    walSignature.Length, walSignature.UtcTicks,
                    shmSignature.Length, shmSignature.UtcTicks);

                current[relative] = all;

                if (previous.TryGetValue(relative, out var old) && old.Equals(all) && File.Exists(Path.Combine(StagingDirectory, relative)))
                    continue;

                if (!TryCopyWithSideFiles(source, wal, shm, Path.Combine(StagingDirectory, relative)))
                {
                    current.Remove(relative);
                    _warn?.Invoke($"hot-sync 复制失败，跳过本次副本：{relative}");
                }
            }

            SaveSignatures(current);
            return StagingDirectory;
        }

        /// <summary>返回 staging 中某一类库的路径；没有匹配时返回 null。</summary>
        public string FindStagedDatabase(Func<string, bool> predicate)
        {
            if (!Directory.Exists(StagingDirectory))
                return null;
            return Directory.GetFiles(StagingDirectory, "*.db", SearchOption.AllDirectories)
                .FirstOrDefault(p => predicate(RelativePath(StagingDirectory, p)));
        }

        public IEnumerable<string> FindStagedMessageDatabases()
        {
            if (!Directory.Exists(StagingDirectory))
                return Enumerable.Empty<string>();
            return Directory.GetFiles(StagingDirectory, "message_*.db", SearchOption.AllDirectories)
                .Where(p => MessageDbRegex.IsMatch(Path.GetFileName(p)))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }

        public static int GetShard(string dbPath)
        {
            var match = MessageDbRegex.Match(Path.GetFileName(dbPath ?? string.Empty));
            return match.Success && int.TryParse(match.Groups[1].Value, out var shard) ? shard : 0;
        }

        private static string ResolveDbStorage(WeChatDatabaseInfo info)
        {
            if (!string.IsNullOrWhiteSpace(info.DbStorage) && Directory.Exists(info.DbStorage))
                return Path.GetFullPath(info.DbStorage);

            var root = info.WeChatStorageRoot;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return null;

            var candidates = new List<string>
            {
                Path.Combine(root, info.OwnerWxId ?? string.Empty, "db_storage"),
                Path.Combine(root, "db_storage")
            };
            var found = candidates.FirstOrDefault(Directory.Exists);
            if (found != null)
                return found;

            return Directory.GetDirectories(root, "db_storage", SearchOption.AllDirectories).FirstOrDefault();
        }

        private static IEnumerable<string> FindSourceDatabases(string root)
        {
            var result = new List<string>();
            foreach (var file in Directory.GetFiles(root, "*.db", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("message_fts", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("message_resource", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("media_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("contact_fts", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("sns_fts", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool needed =
                    string.Equals(name, "contact.db", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "sns.db", StringComparison.OrdinalIgnoreCase) ||
                    MessageDbRegex.IsMatch(name);
                if (needed)
                    result.Add(file);
            }
            return result.OrderBy(p => p, StringComparer.OrdinalIgnoreCase);
        }

        private bool TryCopyWithSideFiles(string source, string wal, string shm, string destination)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    CopyFileStable(source, destination);
                    CopySideFile(wal, destination + "-wal");
                    CopySideFile(shm, destination + "-shm");
                    return true;
                }
                catch (IOException) when (attempt < 3)
                {
                    System.Threading.Thread.Sleep(200 * attempt);
                }
                catch (UnauthorizedAccessException) when (attempt < 3)
                {
                    System.Threading.Thread.Sleep(200 * attempt);
                }
            }
            return false;
        }

        private static void CopyFileStable(string source, string destination)
        {
            var dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tmp = destination + ".tmp";
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, true))
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, true))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            File.Move(tmp, destination, true);
        }

        private static void CopySideFile(string source, string destination)
        {
            if (!File.Exists(source))
            {
                if (File.Exists(destination))
                    File.Delete(destination);
                return;
            }
            CopyFileStable(source, destination);
        }

        private static FileSignature GetSignature(string path)
        {
            var info = new FileInfo(path);
            return new FileSignature(info.Length, info.LastWriteTimeUtc.Ticks, 0, 0, 0, 0);
        }

        private static string RelativePath(string root, string file)
        {
            var relative = Path.GetRelativePath(root, file);
            return relative.Replace(Path.DirectorySeparatorChar, '/');
        }

        private static string SafeName(string value)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                value = value.Replace(c, '_');
            return string.IsNullOrWhiteSpace(value) ? "default" : value;
        }

        private Dictionary<string, FileSignature> LoadSignatures()
        {
            try
            {
                if (!File.Exists(_stateFile))
                    return new Dictionary<string, FileSignature>(StringComparer.OrdinalIgnoreCase);
                var json = File.ReadAllText(_stateFile);
                var data = JsonSerializer.Deserialize<Dictionary<string, FileSignature>>(json);
                return data ?? new Dictionary<string, FileSignature>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, FileSignature>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private void SaveSignatures(Dictionary<string, FileSignature> signatures)
        {
            try
            {
                var dir = Path.GetDirectoryName(_stateFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(_stateFile, JsonSerializer.Serialize(signatures));
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"写 hot-sync 副本指纹失败：{ex.Message}");
            }
        }

        internal readonly struct FileSignature : IEquatable<FileSignature>
        {
            [JsonConstructor]
            public FileSignature(long length, long utcTicks, long walLength, long walTicks, long shmLength, long shmTicks)
            {
                Length = length;
                UtcTicks = utcTicks;
                WalLength = walLength;
                WalTicks = walTicks;
                ShmLength = shmLength;
                ShmTicks = shmTicks;
            }

            public static FileSignature Empty => default;

            public long Length { get; }
            public long UtcTicks { get; }
            public long WalLength { get; }
            public long WalTicks { get; }
            public long ShmLength { get; }
            public long ShmTicks { get; }

            public bool Equals(FileSignature other)
                => Length == other.Length && UtcTicks == other.UtcTicks &&
                   WalLength == other.WalLength && WalTicks == other.WalTicks &&
                   ShmLength == other.ShmLength && ShmTicks == other.ShmTicks;

            public override bool Equals(object obj) => obj is FileSignature other && Equals(other);

            public override int GetHashCode()
                => HashCode.Combine(Length, UtcTicks, WalLength, WalTicks, ShmLength, ShmTicks);
        }
    }
}
