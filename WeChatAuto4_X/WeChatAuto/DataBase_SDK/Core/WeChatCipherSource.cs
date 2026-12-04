using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using WeAutoCommon.Configs;
using ZstdSharp;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// 只读打开 staging 目录里的微信 SQLCipher 数据库。
    /// 只对副本执行 PRAGMA / SELECT，不写微信原库，也不修改 staging 里的 db。
    /// </summary>
    internal sealed class WeChatCipherSource : IDisposable
    {
        private static readonly Lazy<bool> SqliteInitialized = new Lazy<bool>(() =>
        {
            SQLitePCL.Batteries_V2.Init();
            return true;
        });

        internal static void EnsureSqliteInitialized() => _ = SqliteInitialized.Value;

        private readonly SqliteConnection _connection;

        private WeChatCipherSource(SqliteConnection connection)
        {
            _connection = connection;
        }

        public static WeChatCipherSource Open(string dbPath, WeChatConfig config, string databaseKey)
        {
            if (!File.Exists(dbPath))
                throw new FileNotFoundException("staging 数据库不存在", dbPath);

            _ = SqliteInitialized.Value;
            if (string.IsNullOrWhiteSpace(databaseKey))
                throw new InvalidOperationException("未找到当前微信的数据库密钥，无法打开 staging 数据库。");

            Exception last = null;

            // 微信 4.2+ 的 WCDB 改了 SQLCipher 页 1 HMAC 范围，标准 SQLCipher 打不开。
            // raw key 先走逐页 AES-CBC 解密 + WAL 合并，再交给标准 SQLite 查询。
            if (WeChatDbDecryptor.TryPreparePlain(dbPath, databaseKey, out var plainPath, out var decryptError))
            {
                try
                {
                    return OpenPlain(plainPath);
                }
                catch (Exception ex)
                {
                    last = ex;
                }
            }
            else if (decryptError != null)
            {
                last = decryptError;
            }

            foreach (var keyExpression in BuildKeyExpressions(databaseKey))
            {
                SqliteConnection connection = null;
                try
                {
                    var builder = new SqliteConnectionStringBuilder
                    {
                        DataSource = dbPath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false,
                        DefaultTimeout = 15
                    };
                    connection = new SqliteConnection(builder.ToString());
                    connection.Open();

                    ExecuteNonQuery(connection, "PRAGMA query_only = 1;");
                    if (config.SqlCipherPageSize > 0)
                        ExecuteNonQuery(connection, "PRAGMA cipher_page_size = " + config.SqlCipherPageSize + ";");
                    if (config.SqlCipherKdfIter > 0)
                        ExecuteNonQuery(connection, "PRAGMA kdf_iter = " + config.SqlCipherKdfIter + ";");
                    if (!string.IsNullOrWhiteSpace(config.SqlCipherHmacAlgorithm))
                        ExecuteNonQuery(connection, "PRAGMA cipher_hmac_algorithm = " + config.SqlCipherHmacAlgorithm + ";");
                    if (!string.IsNullOrWhiteSpace(config.SqlCipherKdfAlgorithm))
                        ExecuteNonQuery(connection, "PRAGMA cipher_kdf_algorithm = " + config.SqlCipherKdfAlgorithm + ";");

                    // 96 位 hex 是「raw key + 显式 salt」，微信 DB 页 1 前 16 字节为明文头；
                    // 64 位裸 key 的 DB 则把 salt 放在页 1 头部（明文头大小 0）。
                    ExecuteNonQuery(connection, "PRAGMA cipher_plaintext_header_size = " +
                                                (IsRawKeyWithSalt(keyExpression) ? "16" : "0") + ";");

                    ExecuteNonQuery(connection, "PRAGMA key = '" + EscapeLiteral(keyExpression) + "';");

                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
                        var ignored = cmd.ExecuteScalar();
                    }

                    return new WeChatCipherSource(connection);
                }
                catch (Exception ex)
                {
                    last = ex;
                    connection?.Dispose();
                }
            }

            throw new InvalidOperationException(
                "打开微信数据库失败：密钥不匹配、数据库不是 SQLCipher 4，或 staging 副本不完整（" +
                Path.GetFileName(dbPath) + "）。", last);
        }

        private static WeChatCipherSource OpenPlain(string plainPath)
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = plainPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 15
            };
            var connection = new SqliteConnection(builder.ToString());
            try
            {
                connection.Open();
                ExecuteNonQuery(connection, "PRAGMA query_only = 1;");
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
                cmd.ExecuteScalar();
                return new WeChatCipherSource(connection);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public HashSet<string> GetTables()
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ExecuteReader("SELECT name FROM sqlite_master WHERE type = 'table';", reader =>
            {
                if (reader.FieldCount > 0 && reader[0] != DBNull.Value)
                    result.Add(reader.GetString(0));
            });
            return result;
        }

        public bool HasTable(string table) => GetTables().Contains(table);

        public void ExecuteReader(string sql, Action<SqliteDataReader> action)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                action(reader);
        }

        public object ExecuteScalar(string sql)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }

        public DataTable ExecuteDataTable(string sql, params SqliteParameter[] parameters)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = sql;
            if (parameters != null && parameters.Length > 0)
                cmd.Parameters.AddRange(parameters);
            var table = new DataTable();
            using (var reader = cmd.ExecuteReader())
                table.Load(reader);
            return table;
        }

        public static bool HasColumn(DbDataReader reader, string name)
        {
            for (int i = 0; i < reader.FieldCount; i++)
                if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// 去掉原生库字符串里的 NUL。SqlSugar 生成 INSERT 时不会转义 NUL，
        /// 会把 SQLite 解析器打断成 “unrecognized token: '” 之类的错误。
        /// </summary>
        public static string Clean(string value)
            => string.IsNullOrEmpty(value) ? string.Empty : value.Replace("\0", string.Empty);

        public static string Text(DbDataReader reader, string column)
        {
            if (!HasColumn(reader, column))
                return string.Empty;
            var value = reader[column];
            return value == DBNull.Value || value == null ? string.Empty : Clean(value.ToString());
        }

        /// <summary>读取文本列；原生库偶尔把 XML 存成 BLOB，这里统一按 UTF-8 解码。</summary>
        public static string ReadText(DbDataReader reader, string column)
        {
            if (!HasColumn(reader, column))
                return string.Empty;
            var value = reader[column];
            if (value == DBNull.Value || value == null)
                return string.Empty;
            if (value is byte[] bytes)
                return Clean(Encoding.UTF8.GetString(bytes));
            return Clean(value.ToString());
        }

        public static long Int64(DbDataReader reader, string column, long defaultValue = 0)
        {
            if (!HasColumn(reader, column))
                return defaultValue;
            var value = reader[column];
            if (value == DBNull.Value || value == null)
                return defaultValue;
            if (value is long l) return l;
            if (value is int i) return i;
            if (value is short s) return s;
            if (value is byte b) return b;
            if (long.TryParse(value.ToString(), out var parsed)) return parsed;
            return defaultValue;
        }

        public static int Int32(DbDataReader reader, string column, int defaultValue = 0)
            => (int)Int64(reader, column, defaultValue);

        public static byte[] Blob(DbDataReader reader, string column)
        {
            if (!HasColumn(reader, column))
                return Array.Empty<byte>();
            var value = reader[column];
            if (value == DBNull.Value || value == null)
                return Array.Empty<byte>();
            return value as byte[] ?? Array.Empty<byte>();
        }

        /// <summary>
        /// 读取 message_content：WCDB_CT_message_content = 4 时是 zstd 压缩字节流。
        /// </summary>
        public static string ReadMessageContent(DbDataReader reader)
        {
            if (!HasColumn(reader, "message_content"))
                return string.Empty;

            var value = reader["message_content"];
            if (value == DBNull.Value || value == null)
                return string.Empty;

            if (value is string text)
                return Clean(text);

            if (value is not byte[] bytes || bytes.Length == 0)
                return string.Empty;

            int compressionType = Int32(reader, "WCDB_CT_message_content");
            if (compressionType == 4)
            {
                try
                {
                    using var decompressor = new Decompressor();
                    return Clean(Encoding.UTF8.GetString(decompressor.Unwrap(bytes)));
                }
                catch
                {
                    // 少数记录带有自定义长度头，跳过前 4 字节再试一次。
                    try
                    {
                        if (bytes.Length > 4)
                        {
                            using var decompressor = new Decompressor();
                            var tail = new byte[bytes.Length - 4];
                            Buffer.BlockCopy(bytes, 4, tail, 0, tail.Length);
                            return Clean(Encoding.UTF8.GetString(decompressor.Unwrap(tail)));
                        }
                    }
                    catch
                    {
                        // 解压不了就按 UTF-8 原文展示，不丢消息。
                    }
                }
            }

            return Clean(Encoding.UTF8.GetString(bytes));
        }

        public static string Quote(string identifier)
            => "\"" + (identifier ?? string.Empty).Replace("\"", "\"\"") + "\"";

        public void Dispose() => _connection.Dispose();

        private static void ExecuteNonQuery(SqliteConnection connection, string sql)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static List<string> BuildKeyExpressions(string key)
        {
            var result = new List<string>();
            var trimmed = key.Trim();
            var raw = trimmed;
            if (raw.StartsWith("x'", StringComparison.OrdinalIgnoreCase) && raw.EndsWith("'"))
                raw = raw.Substring(2, raw.Length - 3);

            if (IsHex(raw))
            {
                result.Add("x'" + raw + "'");
                if (raw.Length == 64)
                    result.Add(raw);
                return result;
            }

            try
            {
                var bytes = Convert.FromBase64String(raw);
                if (bytes.Length > 0)
                {
                    result.Add("x'" + ToHex(bytes) + "'");
                    return result;
                }
            }
            catch
            {
                // 不是 Base64，按文本口令处理。
            }

            result.Add(trimmed);
            return result;
        }

        private static bool IsRawKeyWithSalt(string expression)
        {
            var trimmed = expression?.Trim() ?? string.Empty;
            if (!trimmed.StartsWith("x'", StringComparison.OrdinalIgnoreCase) || !trimmed.EndsWith("'"))
                return false;
            return trimmed.Length - 3 == 96;
        }

        private static bool IsHex(string value)
        {
            if (value.Length == 0 || (value.Length & 1) != 0)
                return false;
            foreach (var c in value)
                if (!Uri.IsHexDigit(c))
                    return false;
            return true;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string EscapeLiteral(string value)
            => value.Replace("'", "''");
    }
}
