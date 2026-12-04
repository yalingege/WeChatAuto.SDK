using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using WeChatAuto.Utils;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// 微信 4.x WCDB 数据库逐页解密器。
    /// <para>
    /// 微信 4.2+ 的 WCDB 修改了 SQLCipher 页 1 的 HMAC 计算范围（把页尾 IV 也算进去），
    /// 标准 <c>SQLitePCLRaw.bundle_e_sqlcipher</c> 无法直接打开。这里按
    /// wechatauto-replica 的算法手工做 AES-CBC 解密，并把 <c>-wal</c> 加密帧合并进
    /// 明文副本，最后交给标准 SQLite 查询。
    /// </para>
    /// <para>只写 <c>%LOCALAPPDATA%\WeChatAuto\decrypted</c> 下的缓存文件，不写微信原库。</para>
    /// </summary>
    internal static class WeChatDbDecryptor
    {
        private const int PageSize = 4096;
        private const int ReserveSize = 80; // IV(16) + HMAC(64)
        private const int WalHeaderSize = 32;
        private const int WalFrameSize = 4120; // 24 字节帧头 + 4096 加密页
        private const string StampVersion = "wcdb-plain-v1";
        private const int EncryptedPageDataSize = PageSize - ReserveSize; // 4016

        private static readonly byte[] SqliteMagic = Encoding.ASCII.GetBytes("SQLite format 3\0");
        private static readonly ConcurrentDictionary<string, object> PathLocks =
            new ConcurrentDictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 尝试把 raw key 数据库解密成明文副本。返回 <c>false</c> 表示 key 不是 raw key
        /// （例如文本口令），调用方应回退到原有 SQLCipher 路径。
        /// </summary>
        public static bool TryPreparePlain(
            string dbPath,
            string databaseKey,
            out string plainPath,
            out Exception error)
        {
            plainPath = null;
            error = null;
            if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
                return false;
            if (!TryParseRawKey(databaseKey, out var key))
                return false;

            var fullPath = Path.GetFullPath(dbPath);
            var gate = PathLocks.GetOrAdd(fullPath, _ => new object());
            lock (gate)
            {
                try
                {
                    plainPath = EnsurePlain(fullPath, key);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex;
                    plainPath = null;
                    return false;
                }
            }
        }

        /// <summary>判断 key 是否是 <c>x'64/96 hex'</c> 或裸 64/96 hex。</summary>
        public static bool TryParseRawKey(string databaseKey, out byte[] key)
        {
            key = null;
            if (string.IsNullOrWhiteSpace(databaseKey))
                return false;

            var raw = databaseKey.Trim();
            if (raw.StartsWith("x'", StringComparison.OrdinalIgnoreCase) && raw.EndsWith("'"))
                raw = raw.Substring(2, raw.Length - 3);
            if ((raw.Length != 64 && raw.Length != 96) || !raw.All(Uri.IsHexDigit))
                return false;

            try
            {
                key = Convert.FromHexString(raw);
                return key.Length == 32 || key.Length == 48;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static string EnsurePlain(string dbPath, byte[] key)
        {
            var dbInfo = new FileInfo(dbPath);
            var walPath = dbPath + "-wal";
            var walInfo = new FileInfo(walPath);
            var walExists = walInfo.Exists;
            var dbLength = dbInfo.Length;
            var dbTicks = dbInfo.LastWriteTimeUtc.Ticks;
            var walLength = walExists ? walInfo.Length : 0;
            var walTicks = walExists ? walInfo.LastWriteTimeUtc.Ticks : 0;

            var page1 = ReadFirstPage(dbPath);
            if (key.Length == 48 && page1.Length >= 16 &&
                key.AsSpan(32, 16).SequenceEqual(page1.AsSpan(0, 16)))
            {
                // 96 hex 但显式 salt 与文件头一致：本质是标准裸 key，按 32 字节处理。
                key = key.Take(32).ToArray();
            }
            var plaintextHeader = key.Length == 48;
            var key32 = key.Length == 48 ? key.Take(32).ToArray() : key;
            var keyId = Convert.ToHexString(key32).ToLowerInvariant() + (plaintextHeader ? "p" : "s");

            var plainPath = BuildPlainPath(dbPath);
            var stampPath = plainPath + ".stamp";
            Directory.CreateDirectory(Path.GetDirectoryName(plainPath) ?? WeChatLocalPaths.Root);

            var old = ReadStamp(stampPath);
            if (old != null &&
                string.Equals(old.Version, StampVersion, StringComparison.Ordinal) &&
                old.DbLength == dbLength && old.DbTicks == dbTicks &&
                old.WalLength == walLength && old.WalTicks == walTicks &&
                string.Equals(old.KeyId, keyId, StringComparison.Ordinal) &&
                File.Exists(plainPath) && Validate(plainPath))
            {
                return plainPath;
            }

            var full = old == null || old.DbLength != dbLength || old.DbTicks != dbTicks ||
                       walLength < old.WalLength || walLength == 0 || !File.Exists(plainPath);
            var applied = full ? 0 : old.AppliedFrames;

            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    if (full)
                    {
                        var temp = plainPath + ".tmp";
                        DecryptFile(dbPath, temp, key32, plaintextHeader);
                        File.Move(temp, plainPath, true);
                        applied = 0;
                    }

                    applied = walLength > WalHeaderSize
                        ? MergeWal(plainPath, walPath, key32, plaintextHeader, applied)
                        : 0;

                    if (Validate(plainPath))
                    {
                        WriteStamp(stampPath, new Stamp
                        {
                            Version = StampVersion,
                            DbLength = dbLength,
                            DbTicks = dbTicks,
                            WalLength = walLength,
                            WalTicks = walTicks,
                            KeyId = keyId,
                            AppliedFrames = applied
                        });
                        return plainPath;
                    }
                }
                catch
                {
                    // 合并/替换失败时下一轮强制全量重建。
                }

                full = true;
                applied = 0;
            }

            throw new InvalidOperationException(
                "微信数据库解密失败（WAL 合并后仍不是有效 SQLite）：" + Path.GetFileName(dbPath));
        }

        private static string BuildPlainPath(string dbPath)
        {
            var full = Path.GetFullPath(dbPath);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant()));
            var id = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
            return Path.Combine(WeChatLocalPaths.Root, "decrypted", id + "_" + Path.GetFileName(full) + ".plain.db");
        }

        private static byte[] ReadFirstPage(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var page = new byte[PageSize];
            var total = 0;
            while (total < page.Length)
            {
                var read = stream.Read(page, total, page.Length - total);
                if (read == 0)
                    break;
                total += read;
            }
            return total == PageSize ? page : page.Take(total).ToArray();
        }

        private static void DecryptFile(string source, string destination, byte[] key32, bool plaintextHeader)
        {
            var dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
            var page = new byte[PageSize];
            var pgno = 1u;
            while (true)
            {
                var total = 0;
                while (total < page.Length)
                {
                    var read = input.Read(page, total, page.Length - total);
                    if (read == 0)
                        break;
                    total += read;
                }
                if (total == 0)
                    break;
                if (total < page.Length)
                    Array.Clear(page, total, page.Length - total);

                var plain = DecryptPage(key32, plaintextHeader, page, pgno);
                output.Write(plain, 0, plain.Length);
                pgno++;
                if (total < page.Length)
                    break;
            }
        }

        private static int MergeWal(
            string plainPath,
            string walPath,
            byte[] key32,
            bool plaintextHeader,
            int fromFrame)
        {
            if (!File.Exists(plainPath) || !File.Exists(walPath))
                return fromFrame;

            var walLength = new FileInfo(walPath).Length;
            if (walLength <= WalHeaderSize)
                return 0;
            var frameCount = (int)((walLength - WalHeaderSize) / WalFrameSize);
            if (frameCount <= fromFrame)
                return fromFrame;

            using var output = new FileStream(plainPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            using var wal = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            var header = new byte[WalHeaderSize];
            if (wal.Read(header, 0, header.Length) != header.Length)
                return fromFrame;
            var walSalt = new byte[8];
            Buffer.BlockCopy(header, 16, walSalt, 0, 8);

            var frameHeader = new byte[24];
            var page = new byte[PageSize];
            var last = fromFrame;
            uint maxPgno = 0;

            for (var i = fromFrame; i < frameCount; i++)
            {
                wal.Seek(WalHeaderSize + (long)i * WalFrameSize, SeekOrigin.Begin);
                if (wal.Read(frameHeader, 0, frameHeader.Length) != frameHeader.Length)
                    break;
                if (wal.Read(page, 0, page.Length) != page.Length)
                    break;

                var pgno = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(0, 4));
                last = i + 1;
                if (pgno == 0 || !frameHeader.AsSpan(8, 8).SequenceEqual(walSalt))
                    continue;

                var plain = DecryptPage(key32, plaintextHeader, page, pgno);
                if (!IsValidPage(plain, pgno, plaintextHeader))
                    continue;

                output.Seek((long)(pgno - 1) * PageSize, SeekOrigin.Begin);
                output.Write(plain, 0, plain.Length);
                maxPgno = Math.Max(maxPgno, pgno);
            }

            output.Flush();

            var dbPages = (uint)((output.Length + PageSize - 1) / PageSize);
            output.Seek(0, SeekOrigin.Begin);
            var page1 = new byte[PageSize];
            if (output.Read(page1, 0, page1.Length) == page1.Length)
            {
                var headerPages = BinaryPrimitives.ReadUInt32BigEndian(page1.AsSpan(28, 4));
                var newPages = Math.Max(headerPages, Math.Max(maxPgno, dbPages));
                if (newPages != headerPages)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(page1.AsSpan(28, 4), newPages);
                    output.Seek(0, SeekOrigin.Begin);
                    output.Write(page1, 0, page1.Length);
                    output.Flush();
                }
            }
            return last;
        }

        private static byte[] DecryptPage(byte[] key32, bool plaintextHeader, byte[] page, uint pgno)
        {
            var iv = new byte[16];
            Buffer.BlockCopy(page, EncryptedPageDataSize, iv, 0, iv.Length);

            var plain = new byte[PageSize];
            if (pgno == 1)
            {
                var encrypted = new byte[EncryptedPageDataSize - 16];
                Buffer.BlockCopy(page, 16, encrypted, 0, encrypted.Length);
                var decrypted = AesCbcDecrypt(key32, iv, encrypted);
                if (plaintextHeader)
                    Buffer.BlockCopy(page, 0, plain, 0, 16);
                else
                    Buffer.BlockCopy(SqliteMagic, 0, plain, 0, 16);
                Buffer.BlockCopy(decrypted, 0, plain, 16, decrypted.Length);
            }
            else
            {
                var encrypted = new byte[EncryptedPageDataSize];
                Buffer.BlockCopy(page, 0, encrypted, 0, encrypted.Length);
                var decrypted = AesCbcDecrypt(key32, iv, encrypted);
                Buffer.BlockCopy(decrypted, 0, plain, 0, decrypted.Length);
            }
            return plain;
        }

        private static byte[] AesCbcDecrypt(byte[] key32, byte[] iv, byte[] data)
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = key32;
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            return decryptor.TransformFinalBlock(data, 0, data.Length);
        }

        private static bool IsValidPage(byte[] page, uint pgno, bool plaintextHeader)
        {
            if (page.Length != PageSize)
                return false;
            if (pgno == 1)
                return plaintextHeader
                    ? page[16] == 1 && page[17] == 1
                    : page.AsSpan(0, 16).SequenceEqual(SqliteMagic);
            return page[0] == 0 || page[0] == 2 || page[0] == 5 || page[0] == 10 || page[0] == 13;
        }

        private static bool Validate(string path)
        {
            try
            {
                WeChatCipherSource.EnsureSqliteInitialized();
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                    DefaultTimeout = 5
                };
                using var connection = new SqliteConnection(builder.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT count(*) FROM sqlite_master;";
                command.ExecuteScalar();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Stamp ReadStamp(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                var parts = File.ReadAllText(path).Split('|');
                if (parts.Length != 7)
                    return null;
                return new Stamp
                {
                    Version = parts[0],
                    DbLength = long.Parse(parts[1]),
                    DbTicks = long.Parse(parts[2]),
                    WalLength = long.Parse(parts[3]),
                    WalTicks = long.Parse(parts[4]),
                    KeyId = parts[5],
                    AppliedFrames = int.Parse(parts[6])
                };
            }
            catch
            {
                return null;
            }
        }

        private static void WriteStamp(string path, Stamp stamp)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, string.Join("|", new[]
            {
                stamp.Version,
                stamp.DbLength.ToString(),
                stamp.DbTicks.ToString(),
                stamp.WalLength.ToString(),
                stamp.WalTicks.ToString(),
                stamp.KeyId,
                stamp.AppliedFrames.ToString()
            }));
            File.Move(tmp, path, true);
        }

        private sealed class Stamp
        {
            public string Version { get; set; }
            public long DbLength { get; set; }
            public long DbTicks { get; set; }
            public long WalLength { get; set; }
            public long WalTicks { get; set; }
            public string KeyId { get; set; }
            public int AppliedFrames { get; set; }
        }
    }
}
