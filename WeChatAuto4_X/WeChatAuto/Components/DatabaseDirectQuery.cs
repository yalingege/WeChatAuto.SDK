using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using WeAutoCommon.Configs;
using WeChatAuto.DataBase_SDK.Core;

namespace WeChatAuto.Components
{
    /// <summary>
    /// 微信加密数据库直读入口：不建中间库，直接对 staging 里的只读 SQLCipher 副本执行 SELECT。
    /// <para>仍然不写微信原库；SQL 只允许 SELECT / WITH ... SELECT。</para>
    /// </summary>
    public sealed class DatabaseDirectQuery
    {
        private readonly WeChatConfig _config;
        private readonly StagingSnapshotService _snapshot;
        private readonly string _key;
        private readonly IReadOnlyDictionary<string, string> _dbKeys;

        internal DatabaseDirectQuery(
            WeChatConfig config,
            StagingSnapshotService snapshot,
            string key,
            IReadOnlyDictionary<string, string> dbKeys = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            _key = key;
            _dbKeys = dbKeys;
        }

        /// <summary>返回当前可用的原生库文件；后台热同步会持续刷新 staging 副本。</summary>
        public IReadOnlyList<string> Refresh() => GetDatabaseFiles();

        /// <summary>列出当前 staging 中的原生库（相对路径）。</summary>
        public IReadOnlyList<string> GetDatabaseFiles()
            => _snapshot.FindStagedDatabase(_ => true) == null
                ? Array.Empty<string>()
                : Directory.GetFiles(_snapshot.StagingDirectory, "*.db", SearchOption.AllDirectories)
                    .Select(p => p.Substring(_snapshot.StagingDirectory.TrimEnd(Path.DirectorySeparatorChar).Length)
                        .TrimStart(Path.DirectorySeparatorChar, '/')
                        .Replace(Path.DirectorySeparatorChar, '/'))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();

        /// <summary>
        /// 直读某一个原生库。database 可传 contact / sns / message_0，也可传 staging 相对路径。
        /// </summary>
        public DataTable Query(string database, string sql, params SqliteParameter[] parameters)
        {
            DatabaseReadSqlGuard.EnsureReadOnly(sql);
            var path = ResolveDatabase(database);
            using var source = WeChatCipherSource.Open(path, _config, GetKey(path));
            return source.ExecuteDataTable(sql, parameters);
        }

        /// <summary>跨所有 message_N.db 执行同一条只读 SQL，并合并结果。</summary>
        public DataTable QueryAllMessages(string sql, params SqliteParameter[] parameters)
        {
            DatabaseReadSqlGuard.EnsureReadOnly(sql);
            var result = new DataTable();
            foreach (var path in _snapshot.FindStagedMessageDatabases())
            {
                using var source = WeChatCipherSource.Open(path, _config, GetKey(path));
                var part = source.ExecuteDataTable(sql, parameters);
                Merge(result, part);
            }
            return result;
        }

        /// <summary>读取某个原生库的表名。</summary>
        public IReadOnlyList<string> GetTableNames(string database)
        {
            var path = ResolveDatabase(database);
            using var source = WeChatCipherSource.Open(path, _config, GetKey(path));
            return source.GetTables().OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private string ResolveDatabase(string database)
        {
            if (string.IsNullOrWhiteSpace(database))
                throw new ArgumentException("database 不能为空", nameof(database));

            var name = database.Trim().Replace('\\', '/');
            var fileName = Path.GetFileName(name);

            string path;
            if (File.Exists(name))
            {
                path = name;
            }
            else if (fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            {
                path = _snapshot.FindStagedDatabase(relative =>
                    string.Equals(Path.GetFileName(relative), fileName, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                var normalized = name.ToLowerInvariant();
                if (normalized == "contact")
                    fileName = "contact.db";
                else if (normalized == "sns")
                    fileName = "sns.db";
                else if (normalized == "message")
                    fileName = "message_0.db";
                else if (normalized.StartsWith("message_"))
                    fileName = normalized + ".db";
                else
                    fileName = normalized + ".db";

                path = _snapshot.FindStagedDatabase(relative =>
                    string.Equals(Path.GetFileName(relative), fileName, StringComparison.OrdinalIgnoreCase));
            }

            if (path == null)
                throw new FileNotFoundException("staging 中没有找到原生库：" + database);
            return path;
        }

        private string GetKey(string path)
        {
            if (_dbKeys != null && _dbKeys.Count > 0 && !string.IsNullOrWhiteSpace(path))
            {
                var fileName = Path.GetFileName(path).ToLowerInvariant();
                if (_dbKeys.TryGetValue(fileName, out var key) && !string.IsNullOrWhiteSpace(key))
                    return key;
            }
            return _key;
        }

        private static void Merge(DataTable target, DataTable source)
        {
            if (target.Columns.Count == 0)
            {
                foreach (DataColumn column in source.Columns)
                    target.Columns.Add(column.ColumnName, column.DataType);
            }
            foreach (DataRow row in source.Rows)
                target.Rows.Add(row.ItemArray);
        }
    }
}
