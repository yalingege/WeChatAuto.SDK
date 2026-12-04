using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SqlSugar;
using WeAutoCommon.Configs;
using WeChatAuto.Components;
using WeChatAuto.Models;
using WeChatAuto.Utils;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// Database Read 同步引擎：db_storage → staging → SQLCipher 只读 → 中间表增量 UPSERT。
    /// 整个链路只写 staging 副本和中间库，不写微信原库。
    /// </summary>
    internal sealed class DatabaseReadEngine
    {
        private static readonly SemaphoreSlim TargetWriteLock = new SemaphoreSlim(1, 1);

        private readonly WeChatConfig _config;
        private readonly string _stateFile;
        private readonly Action<string> _warn;
        private readonly string _stagingDirectory;

        public DatabaseReadEngine(WeChatConfig config, string wxid, Action<string> warn = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _warn = warn;
            var safeWxid = SafeName(string.IsNullOrWhiteSpace(wxid) ? "default" : wxid);
            _stagingDirectory = Path.Combine(WeChatLocalPaths.StagingRoot, safeWxid);
            _stateFile = Path.Combine(WeChatLocalPaths.HotSyncStateRoot, safeWxid, "sync-state.json");
        }

        public Task SyncOnceAsync(string wxid, string nickname, CancellationToken cancellationToken = default)
            => Task.Run(() => SyncOnce(wxid, nickname, cancellationToken), cancellationToken);

        public void SyncOnce(string wxid, string nickname, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_config.UseDatabaseRead)
                return;

            if (string.IsNullOrWhiteSpace(_config.WeChatStorageRoot))
            {
                var resolved = WeChatStorageRootResolver.Resolve(_config, wxid, msg => _warn?.Invoke(msg));
                if (!string.IsNullOrWhiteSpace(resolved))
                    _warn?.Invoke($"自动识别微信存储位置：{resolved}");
            }

            var account = ResolveAccount(wxid, nickname);
            if (account == null)
                throw new InvalidOperationException(
                    "没有找到当前微信的数据库密钥。请在 wechatkey.dat 中保留密钥条目，或设置 WECHATAUTO_DATABASE_KEY / DatabaseKey 手动指定。");

            if (!string.IsNullOrWhiteSpace(_config.WeChatStorageRoot))
                account.WeChatStorageRoot = _config.WeChatStorageRoot;
            if (!string.IsNullOrWhiteSpace(_config.DbStorage))
                account.DbStorage = _config.DbStorage;

            var snapshot = new StagingSnapshotService(_stagingDirectory, msg => _warn?.Invoke(msg));
            snapshot.EnsureSnapshot(account);

            var state = LoadState();
            EnsureWxidPrefix(state, wxid);

            using var db = CreateTargetDatabase();
            TargetWriteLock.Wait(cancellationToken);
            try
            {
                SyncContacts(db, account, wxid, nickname, state);
                SyncChatRoomMembers(db, account, wxid, nickname, state);
                var contactNames = BuildDisplayNameMap(db, wxid);
                SyncMessages(db, account, snapshot, wxid, nickname, contactNames, state);
                SyncSns(db, account, snapshot, wxid, nickname, contactNames, state);
                SaveState(state);
            }
            finally
            {
                TargetWriteLock.Release();
            }
        }

        public SqlSugarClient CreateQueryClient()
        {
            var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = NormalizeConnectionString(_config.ConnectionString, _config.DbTppe),
                DbType = _config.DbTppe,
                IsAutoCloseConnection = true
            });
            return db;
        }

        /// <summary>创建“不建中间库、直读 staging 加密库”的查询入口。</summary>
        internal DatabaseDirectQuery CreateDirectQuery(string wxid, string nickname)
        {
            var account = ResolveAccount(wxid, nickname)
                ?? throw new InvalidOperationException("没有找到当前微信的数据库密钥，无法直读加密库。");
            var snapshot = new StagingSnapshotService(_stagingDirectory, msg => _warn?.Invoke(msg));
            snapshot.EnsureSnapshot(account);
            return new DatabaseDirectQuery(_config, snapshot, account.Key, account.DbKeys);
        }

        private void SyncContacts(SqlSugarClient db, WeChatDatabaseInfo account, string wxid, string nickname, HotSyncState state)
        {
            var contactDb = FindStagedDatabase("contact.db");
            if (contactDb == null)
                return;

            using var source = WeChatCipherSource.Open(contactDb, _config, GetDbKey(account, contactDb));
            var labelNames = WeChatNativeParsers.ReadContactLabelNames(source);
            var rows = WeChatNativeParsers.ReadContacts(source, nickname, wxid, labelNames);
            if (rows.Count == 0)
                return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existing = db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == wxid)
                .ToList()
                .ToDictionary(c => c.UserName ?? string.Empty, StringComparer.OrdinalIgnoreCase);
            var inserts = new List<WeChatContact>();

            foreach (var row in rows)
            {
                seen.Add(row.UserName);
                if (existing.TryGetValue(row.UserName, out var old))
                {
                    row.Id = old.Id;
                    // 保留 Id（主键）用于 WHERE；忽略它会生成 @Id 但缺少参数。
                    db.Updateable(row).ExecuteCommand();
                }
                else
                {
                    inserts.Add(row);
                }
            }
            if (inserts.Count > 0)
                db.Insertable(inserts).ExecuteCommand();

            foreach (var pair in existing)
            {
                if (seen.Contains(pair.Key) || pair.Value.DeleteFlag == 1)
                    continue;
                db.Updateable<WeChatContact>()
                    .SetColumns(c => new WeChatContact { DeleteFlag = 1 })
                    .Where(c => c.Id == pair.Value.Id)
                    .ExecuteCommand();
            }

            state.SeenContacts[wxid] = seen.ToList();
        }

        private void SyncChatRoomMembers(SqlSugarClient db, WeChatDatabaseInfo account, string wxid, string nickname, HotSyncState state)
        {
            var contactDb = FindStagedDatabase("contact.db");
            if (contactDb == null)
                return;

            using var source = WeChatCipherSource.Open(contactDb, _config, GetDbKey(account, contactDb));
            var rows = WeChatNativeParsers.ReadChatRoomMembers(source, nickname, wxid);
            if (rows.Count == 0)
                return;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existing = db.Queryable<WeChatChatRoomMember>()
                .Where(m => m.FromWechatWxId == wxid)
                .ToList()
                .ToDictionary(m => MemberKey(m.RoomUsername, m.MemberUsername), StringComparer.OrdinalIgnoreCase);
            var inserts = new List<WeChatChatRoomMember>();

            foreach (var row in rows)
            {
                seen.Add(MemberKey(row.RoomUsername, row.MemberUsername));
                if (existing.TryGetValue(MemberKey(row.RoomUsername, row.MemberUsername), out var old))
                {
                    row.Id = old.Id;
                    db.Updateable(row).ExecuteCommand();
                }
                else
                {
                    inserts.Add(row);
                }
            }
            if (inserts.Count > 0)
                db.Insertable(inserts).ExecuteCommand();

            foreach (var pair in existing)
            {
                if (seen.Contains(pair.Key))
                    continue;
                db.Deleteable<WeChatChatRoomMember>()
                    .Where(m => m.Id == pair.Value.Id)
                    .ExecuteCommand();
            }

            state.SeenChatRoomMembers[wxid] = seen.ToList();
        }

        private void SyncMessages(
            SqlSugarClient db,
            WeChatDatabaseInfo account,
            StagingSnapshotService snapshot,
            string wxid,
            string nickname,
            IReadOnlyDictionary<string, string> contactNames,
            HotSyncState state)
        {
            var firstRun = !state.MessageWatermarks.Keys.Any(k => k.StartsWith(wxid + ":", StringComparison.Ordinal));
            var knownUsers = contactNames.Keys.ToList();

            foreach (var dbPath in snapshot.FindStagedMessageDatabases())
            {
                var shard = StagingSnapshotService.GetShard(dbPath);
                using var source = WeChatCipherSource.Open(dbPath, _config, GetDbKey(account, dbPath));
                var tableKeys = source.GetTables()
                    .Where(t => t.StartsWith("Msg_", StringComparison.OrdinalIgnoreCase))
                    .Select(t => MessageKey(wxid, shard, t))
                    .ToList();
                var watermark = tableKeys.Count == 0
                    ? 0
                    : tableKeys.Max(k => state.MessageWatermarks.TryGetValue(k, out var v) ? v : 0);

                var rows = WeChatNativeParsers.ReadMessages(
                    source, shard, nickname, wxid, knownUsers,
                    firstRun ? 0 : watermark,
                    firstRun ? _config.FirstRunDays : 0,
                    out var maxSequence);

                if (firstRun && _config.HotSyncFirstRunTextOnly)
                {
                    foreach (var row in rows)
                        row.MediaSkipped = IsVisualMessage(row.LocalType);
                }

                if (rows.Count > 0)
                {
                    var inserted = UpsertMessages(db, rows, wxid);
                    // 首轮历史不触发推送，只推送启动后的新消息，避免 SSE 瞬间灌满历史。
                    if (!firstRun)
                        DatabaseReadStream.Publish(inserted);
                }

                foreach (var tableKey in tableKeys)
                {
                    if (maxSequence > 0)
                        state.MessageWatermarks[tableKey] = Math.Max(
                            state.MessageWatermarks.TryGetValue(tableKey, out var old) ? old : 0,
                            maxSequence);
                }
            }
        }

        private void SyncSns(
            SqlSugarClient db,
            WeChatDatabaseInfo account,
            StagingSnapshotService snapshot,
            string wxid,
            string nickname,
            IReadOnlyDictionary<string, string> contactNames,
            HotSyncState state)
        {
            var snsDb = snapshot.FindStagedDatabase(relative =>
                string.Equals(Path.GetFileName(relative), "sns.db", StringComparison.OrdinalIgnoreCase));
            if (snsDb == null)
                return;

            using var source = WeChatCipherSource.Open(snsDb, _config, GetDbKey(account, snsDb));
            var posts = WeChatNativeParsers.ReadSnsPosts(
                source, nickname, wxid, contactNames, _config.SnsFirstRunDays, out var seenTids);
            if (posts.Count == 0 && !seenTids.Any())
                return;

            var existing = db.Queryable<WeChatSnsPost>()
                .Where(p => p.FromWechatWxId == wxid)
                .ToList()
                .ToDictionary(p => p.Tid);
            var inserts = new List<WeChatSnsPost>();

            foreach (var post in posts)
            {
                WeChatNativeParsers.FillSnsRelations(post, post.Content, contactNames, out var likes, out var comments, out var media);

                if (existing.TryGetValue(post.Tid, out var old))
                {
                    post.Id = old.Id;
                    if (!string.Equals(old.ContentHash, post.ContentHash, StringComparison.OrdinalIgnoreCase) || old.IsDeleted == true)
                    {
                        db.Updateable(post).ExecuteCommand();
                        ReplaceSnsRelations(db, wxid, post.Tid, likes, comments, media);
                    }
                }
                else
                {
                    inserts.Add(post);
                    // 新帖的互动明细在批量插入后统一写入。
                    post.FromWechat = nickname;
                }
            }

            if (inserts.Count > 0)
            {
                db.Insertable(inserts).ExecuteCommand();
                foreach (var post in inserts)
                {
                    WeChatNativeParsers.FillSnsRelations(post, post.Content, contactNames, out var likes, out var comments, out var media);
                    ReplaceSnsRelations(db, wxid, post.Tid, likes, comments, media);
                }
            }

            // 只在全量扫描时做软删除，避免 SnsFirstRunDays 截断造成误删。
            if (_config.SnsFirstRunDays <= 0)
            {
                var previous = state.SeenSnsTids.TryGetValue(wxid, out var list)
                    ? new HashSet<long>(list)
                    : new HashSet<long>();
                foreach (var tid in previous)
                {
                    if (seenTids.Contains(tid) || !existing.ContainsKey(tid))
                        continue;
                    db.Updateable<WeChatSnsPost>()
                        .SetColumns(p => new WeChatSnsPost { IsDeleted = true })
                        .Where(p => p.FromWechatWxId == wxid && p.Tid == tid)
                        .ExecuteCommand();
                }
            }

            state.SeenSnsTids[wxid] = seenTids.ToList();
        }

        private static void ReplaceSnsRelations(
            SqlSugarClient db,
            string wxid,
            long tid,
            List<WeChatSnsLike> likes,
            List<WeChatSnsComment> comments,
            List<WeChatSnsMedia> media)
        {
            db.Deleteable<WeChatSnsLike>().Where(l => l.FromWechatWxId == wxid && l.Tid == tid).ExecuteCommand();
            db.Deleteable<WeChatSnsComment>().Where(c => c.FromWechatWxId == wxid && c.Tid == tid).ExecuteCommand();
            db.Deleteable<WeChatSnsMedia>().Where(m => m.FromWechatWxId == wxid && m.Tid == tid).ExecuteCommand();
            if (likes.Count > 0) db.Insertable(likes).ExecuteCommand();
            if (comments.Count > 0) db.Insertable(comments).ExecuteCommand();
            if (media.Count > 0) db.Insertable(media).ExecuteCommand();
        }

        private static List<WeChatMessage> UpsertMessages(SqlSugarClient db, List<WeChatMessage> rows, string wxid)
        {
            var existing = db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == wxid && m.LocalId > 0)
                .ToList()
                .ToDictionary(m => MessageBusinessKey(m.ChatUsername, m.Shard, m.LocalId), StringComparer.OrdinalIgnoreCase);

            var inserts = new List<WeChatMessage>();
            foreach (var row in rows)
            {
                var key = MessageBusinessKey(row.ChatUsername, row.Shard, row.LocalId);
                if (existing.TryGetValue(key, out var old))
                {
                    row.Id = old.Id;
                    db.Updateable(row)
                        .IgnoreColumns(m => new { m.IsBotProcessed, m.CreateTime, m.FilePath, m.MediaSkipped })
                        .ExecuteCommand();
                }
                else
                {
                    inserts.Add(row);
                }
            }
            if (inserts.Count > 0)
                db.Insertable(inserts).ExecuteCommand();
            return inserts;
        }

        private static Dictionary<string, string> BuildDisplayNameMap(SqlSugarClient db, string wxid)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var contacts = db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == wxid && c.DeleteFlag == 0)
                .ToList();
            foreach (var c in contacts)
            {
                if (string.IsNullOrWhiteSpace(c.UserName))
                    continue;
                var name = string.IsNullOrWhiteSpace(c.Remark)
                    ? (string.IsNullOrWhiteSpace(c.NickName) ? c.UserName : c.NickName)
                    : c.Remark;
                result[c.UserName] = name;
            }
            return result;
        }

        internal WeChatDatabaseInfo ResolveAccount(string wxid, string nickname)
        {
            var entries = WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile, msg => _warn?.Invoke(msg));
            var matched = entries?.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.OwnerWxId) &&
                                                       string.Equals(e.OwnerWxId, wxid, StringComparison.OrdinalIgnoreCase))
                          ?? entries?.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.NickName) &&
                                                          string.Equals(e.NickName, nickname, StringComparison.Ordinal));

            if (matched == null && entries?.Count == 1 && string.IsNullOrWhiteSpace(_config.DatabaseKey))
                matched = entries[0];

            // 缓存里的密钥可能是微信改密/升级前的旧值，先用页 1 HMAC 校验；
            // 失效则当作没有缓存，走下面的自动提取。
            if (matched != null && string.IsNullOrWhiteSpace(_config.DatabaseKey) &&
                !WeChatKeyExtractor.IsKeyUsable(matched, msg => _warn?.Invoke(msg)))
            {
                _warn?.Invoke("缓存中的数据库密钥已失效，重新从微信进程提取。");
                matched = null;
            }

            if (matched == null && _config.AutoExtractDatabaseKey && string.IsNullOrWhiteSpace(_config.DatabaseKey))
            {
                var scanned = WeChatKeyExtractor.ScanAndCache(_config, msg => _warn?.Invoke(msg));
                matched = scanned?.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.OwnerWxId) &&
                                                       string.Equals(e.OwnerWxId, wxid, StringComparison.OrdinalIgnoreCase))
                          ?? scanned?.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.NickName) &&
                                                          string.Equals(e.NickName, nickname, StringComparison.Ordinal));

                if (matched != null && !WeChatKeyExtractor.IsKeyUsable(matched, msg => _warn?.Invoke(msg)))
                    matched = null;
            }

            if (matched != null)
                return matched;

            // 没有 wechatkey.dat 缓存时，允许通过配置手动指定密钥，避免整个客户端初始化失败。
            if (!string.IsNullOrWhiteSpace(_config.DatabaseKey))
            {
                return new WeChatDatabaseInfo
                {
                    NickName = nickname,
                    OwnerWxId = wxid,
                    Key = _config.DatabaseKey.Trim(),
                    DbStorage = _config.DbStorage,
                    WeChatStorageRoot = _config.WeChatStorageRoot
                };
            }

            return null;
        }

        private string FindStagedDatabase(string fileName)
            => new StagingSnapshotService(_stagingDirectory, msg => _warn?.Invoke(msg))
                .FindStagedDatabase(relative => string.Equals(Path.GetFileName(relative), fileName, StringComparison.OrdinalIgnoreCase));

        private SqlSugarClient CreateTargetDatabase()
        {
            var connectionString = NormalizeConnectionString(_config.ConnectionString, _config.DbTppe);
            var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = connectionString,
                DbType = _config.DbTppe,
                IsAutoCloseConnection = true
            });
            db.DbMaintenance.CreateDatabase();
            db.CodeFirst.InitTables(
                typeof(WeChatContact),
                typeof(WeChatMessage),
                typeof(WeChatChatRoomMember),
                typeof(WeChatSnsPost),
                typeof(WeChatSnsLike),
                typeof(WeChatSnsComment),
                typeof(WeChatSnsMedia));
            return db;
        }

        private static string NormalizeConnectionString(string connectionString, DbType dbType)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
                return "Data Source=wechat.db";

            if (dbType != DbType.Sqlite)
                return connectionString;

            try
            {
                var builder = new SqliteConnectionStringBuilder(connectionString);
                var path = builder.DataSource;
                if (string.IsNullOrWhiteSpace(path))
                    return connectionString;
                if (!Path.IsPathRooted(path))
                    path = Path.GetFullPath(path, AppContext.BaseDirectory);
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                builder.DataSource = path;
                return builder.ToString();
            }
            catch
            {
                return connectionString;
            }
        }

        private HotSyncState LoadState()
        {
            try
            {
                if (!File.Exists(_stateFile))
                    return new HotSyncState();
                return JsonSerializer.Deserialize<HotSyncState>(File.ReadAllText(_stateFile)) ?? new HotSyncState();
            }
            catch
            {
                return new HotSyncState();
            }
        }

        private void SaveState(HotSyncState state)
        {
            try
            {
                var dir = Path.GetDirectoryName(_stateFile);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(_stateFile, JsonSerializer.Serialize(state));
            }
            catch (Exception ex)
            {
                _warn?.Invoke($"写 hot-sync 水位失败：{ex.Message}");
            }
        }

        private static void EnsureWxidPrefix(HotSyncState state, string wxid)
        {
            if (!state.SeenContacts.ContainsKey(wxid))
                state.SeenContacts[wxid] = new List<string>();
            if (!state.SeenChatRoomMembers.ContainsKey(wxid))
                state.SeenChatRoomMembers[wxid] = new List<string>();
            if (!state.SeenSnsTids.ContainsKey(wxid))
                state.SeenSnsTids[wxid] = new List<long>();
        }

        private static string GetDbKey(WeChatDatabaseInfo account, string dbPath)
        {
            if (account?.DbKeys != null && account.DbKeys.Count > 0 && !string.IsNullOrWhiteSpace(dbPath))
            {
                var fileName = Path.GetFileName(dbPath).ToLowerInvariant();
                if (account.DbKeys.TryGetValue(fileName, out var key) && !string.IsNullOrWhiteSpace(key))
                    return key;
            }
            return account?.Key;
        }

        private static string MessageKey(string wxid, int shard, string table)
            => wxid + ":" + shard + ":" + table;

        private static string MessageBusinessKey(string chat, int shard, long localId)
            => (chat ?? string.Empty) + "|" + shard.ToString() + "|" + localId.ToString();

        private static string MemberKey(string room, string member)
            => (room ?? string.Empty) + "|" + (member ?? string.Empty);

        private static bool IsVisualMessage(long localType)
        {
            long baseType = (long)(uint)localType;
            return baseType == 3 || baseType == 43 || baseType == 49;
        }

        private static string SafeName(string value)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                value = value.Replace(c, '_');
            return value;
        }

        private sealed class HotSyncState
        {
            public HotSyncState()
            {
            }

            public Dictionary<string, long> MessageWatermarks { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<string>> SeenContacts { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<string>> SeenChatRoomMembers { get; set; } = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, List<long>> SeenSnsTids { get; set; } = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
