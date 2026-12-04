using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using SqlSugar;
using WeAutoCommon.Configs;
using WeChatAuto.DataBase_SDK.Core;
using WeChatAuto.Models;

namespace WeChatAuto.Components
{
    /// <summary>
    /// Database Read 查询入口。所有查询都走中间库，不会访问微信原库。
    /// 多微信场景统一用当前客户端的 wxid 做账号隔离。
    /// </summary>
    public sealed class DatabaseReadQuery : IDisposable
    {
        private readonly WeChatConfig _config;
        private readonly string _wxid;
        private readonly SqlSugarClient _db;
        private bool _disposed;

        internal DatabaseReadQuery(WeChatConfig config, string wxid, DatabaseReadEngine engine)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _wxid = wxid ?? string.Empty;
            _db = engine.CreateQueryClient();
        }

        /// <summary>当前账号的全部有效联系人（已排除软删除）。</summary>
        public List<WeChatContact> GetAllContacts()
        {
            EnsureEnabled();
            return _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0)
                .OrderBy(c => c.UserName)
                .ToList();
        }

        /// <summary>按 username（wxid / 群 id）精确获取联系人，已删除返回 null。</summary>
        public WeChatContact GetContact(string userName)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(userName))
                return null;
            return _db.Queryable<WeChatContact>()
                .First(c => c.FromWechatWxId == _wxid && c.UserName == userName && c.DeleteFlag == 0);
        }

        /// <summary>按 UserName / NickName / Remark / Alias 模糊查找。</summary>
        public List<WeChatContact> FindContacts(string keyword)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<WeChatContact>();
            return _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0 &&
                            (c.UserName.Contains(keyword) || c.NickName.Contains(keyword) ||
                             c.Remark.Contains(keyword) || c.Alias.Contains(keyword)))
                .OrderBy(c => c.UserName)
                .ToList();
        }

        /// <summary>按 WxId / UserName 查找联系人。</summary>
        public List<WeChatContact> GetContactsByWxId(string wxid)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(wxid))
                return new List<WeChatContact>();
            return _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0 && c.UserName == wxid)
                .ToList();
        }

        /// <summary>按昵称查找联系人。</summary>
        public List<WeChatContact> GetContactsByNickName(string nickName)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(nickName))
                return new List<WeChatContact>();
            return _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0 && c.NickName == nickName)
                .ToList();
        }

        /// <summary>按备注查找联系人。</summary>
        public List<WeChatContact> GetContactsByRemark(string remark)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(remark))
                return new List<WeChatContact>();
            return _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0 && c.Remark == remark)
                .ToList();
        }

        /// <summary>按显示名（备注 &gt; 微信号 &gt; 昵称 &gt; UserName）精确查找，重名取 UserName 最小的一条。</summary>
        public WeChatContact GetContactWithShowName(string showName)
            => GetContactsWithShowName(showName).FirstOrDefault();

        /// <summary>按显示名精确查找，返回所有重名联系人。</summary>
        public List<WeChatContact> GetContactsWithShowName(string showName)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(showName))
                return new List<WeChatContact>();
            return GetAllContacts()
                .Where(c => string.Equals(c.ShowName, showName, StringComparison.Ordinal))
                .OrderBy(c => c.UserName)
                .ToList();
        }

        /// <summary>获取当前账号的群列表。</summary>
        public List<WeChatContact> GetAllChatRooms()
        {
            EnsureEnabled();
            return _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0 && c.UserName.EndsWith("@chatroom"))
                .OrderBy(c => c.UserName)
                .ToList();
        }

        /// <summary>按群名关键字和联系人类型筛选群。</summary>
        public List<WeChatContact> GetChatRooms(string keyword = null, int? localType = null)
        {
            EnsureEnabled();
            var query = _db.Queryable<WeChatContact>()
                .Where(c => c.FromWechatWxId == _wxid && c.DeleteFlag == 0 && c.UserName.EndsWith("@chatroom"));
            if (!string.IsNullOrWhiteSpace(keyword))
                query = query.Where(c => c.NickName.Contains(keyword) || c.Remark.Contains(keyword) ||
                                         c.Alias.Contains(keyword) || c.UserName.Contains(keyword));
            if (localType.HasValue)
                query = query.Where(c => c.LocalType == localType.Value);
            return query.OrderBy(c => c.UserName).ToList();
        }

        /// <summary>按联系人类型筛选群。</summary>
        public List<WeChatContact> GetChatRoomsByLocalType(int localType)
            => GetChatRooms(null, localType);

        /// <summary>按显示名获取群，重名时取 UserName 最小的一条。</summary>
        public WeChatContact GetChatRoomWithShowName(string showName)
            => GetAllChatRooms().FirstOrDefault(c => string.Equals(c.ShowName, showName, StringComparison.Ordinal));

        /// <summary>获取群成员；群名 / 成员名请联 wechat_contact。</summary>
        public List<WeChatChatRoomMember> GetRoomMembers(string roomUsername)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(roomUsername))
                return new List<WeChatChatRoomMember>();
            return _db.Queryable<WeChatChatRoomMember>()
                .Where(m => m.FromWechatWxId == _wxid && m.RoomUsername == roomUsername)
                .OrderBy(m => m.MemberUsername)
                .ToList();
        }

        /// <summary>按会话取聊天记录，默认从新到旧。</summary>
        public List<WeChatMessage> GetChatMessages(string chatUsername, int take = 100, long beforeSortSeq = 0)
        {
            EnsureEnabled();
            var query = _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid && m.ChatUsername == chatUsername);
            if (beforeSortSeq > 0)
                query = query.Where(m => m.SortSeq < beforeSortSeq);
            return query.OrderBy(m => m.SortSeq, OrderByType.Desc).Take(take).ToList();
        }

        /// <summary>取当前账号最近消息，从新到旧。</summary>
        public List<WeChatMessage> GetRecentChatMessages(int take = 100)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid)
                .OrderBy(m => m.SortSeq, OrderByType.Desc)
                .Take(take)
                .ToList();
        }

        /// <summary>取指定会话最近消息，从新到旧。</summary>
        public List<WeChatMessage> GetRecentChatMessages(string chatUsername, int take = 100)
            => GetChatMessages(chatUsername, take);

        /// <summary>取指定水位之后的新消息，从旧到新。Bot 记住返回行里最大的 SortSeq 即可。</summary>
        public List<WeChatMessage> GetNewMessages(long afterSortSeq, int take = 1000)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid && m.SortSeq > afterSortSeq)
                .OrderBy(m => m.SortSeq, OrderByType.Asc)
                .Take(take)
                .ToList();
        }

        /// <summary>取指定 Unix 秒之后的消息，从旧到新。</summary>
        public List<WeChatMessage> GetMessagesSince(long sinceUnixSeconds, int take = 1000)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid && m.MsgCreateTime >= sinceUnixSeconds)
                .OrderBy(m => m.MsgCreateTime, OrderByType.Asc)
                .Take(take)
                .ToList();
        }

        /// <summary>按消息时间区间取消息，从旧到新。</summary>
        public List<WeChatMessage> GetMessagesByTime(long fromUnixSeconds, long toUnixSeconds, int take = 1000)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid &&
                            m.MsgCreateTime >= fromUnixSeconds && m.MsgCreateTime <= toUnixSeconds)
                .OrderBy(m => m.MsgCreateTime, OrderByType.Asc)
                .Take(take)
                .ToList();
        }

        /// <summary>当前账号已同步消息的最大 SortSeq，没有消息时返回 0。</summary>
        public long GetMaxSortSeq()
        {
            EnsureEnabled();
            var value = _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid)
                .Max(m => (long?)m.SortSeq);
            return value ?? 0;
        }

        /// <summary>按关键词搜索正文，从新到旧。</summary>
        public List<WeChatMessage> SearchMessages(string keyword, int take = 100)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<WeChatMessage>();
            return _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid &&
                            (m.Content.Contains(keyword) || m.RecordItem.Contains(keyword) ||
                             m.QuoteContent.Contains(keyword)))
                .OrderBy(m => m.SortSeq, OrderByType.Desc)
                .Take(take)
                .ToList();
        }

        /// <summary>在指定会话内按关键词搜索正文。</summary>
        public List<WeChatMessage> SearchMessages(string keyword, string chatUsername, int take = 100)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<WeChatMessage>();
            var query = _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid && m.ChatUsername == chatUsername &&
                            (m.Content.Contains(keyword) || m.RecordItem.Contains(keyword) ||
                             m.QuoteContent.Contains(keyword)));
            return query.OrderBy(m => m.SortSeq, OrderByType.Desc).Take(take).ToList();
        }

        /// <summary>按关键词搜索全部匹配消息，不限制条数。</summary>
        public List<WeChatMessage> SearchAllMessages(string keyword)
        {
            EnsureEnabled();
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<WeChatMessage>();
            return _db.Queryable<WeChatMessage>()
                .Where(m => m.FromWechatWxId == _wxid &&
                            (m.Content.Contains(keyword) || m.RecordItem.Contains(keyword) ||
                             m.QuoteContent.Contains(keyword)))
                .OrderBy(m => m.SortSeq, OrderByType.Desc)
                .ToList();
        }

        /// <summary>取当前账号最近朋友圈动态，从新到旧。</summary>
        public List<WeChatSnsPost> GetSnsPosts(int take = 100)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatSnsPost>()
                .Where(p => p.FromWechatWxId == _wxid && p.IsDeleted != true)
                .OrderBy(p => p.CreateTime, OrderByType.Desc)
                .Take(take)
                .ToList();
        }

        /// <summary>兼容旧调用：refreshSNS 参数在后台同步模型下无需显式传入。</summary>
        public List<WeChatSnsPost> GetSnsPosts(int take, bool refreshSNS) => GetSnsPosts(take);

        /// <summary>按 tid 取朋友圈动态。</summary>
        public WeChatSnsPost GetSnsPost(long tid)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatSnsPost>()
                .First(p => p.FromWechatWxId == _wxid && p.Tid == tid);
        }

        /// <summary>按发布时间范围取朋友圈动态（Unix 秒，含边界）。</summary>
        public List<WeChatSnsPost> GetSnsPostsByDate(long fromUnixSeconds, long toUnixSeconds)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatSnsPost>()
                .Where(p => p.FromWechatWxId == _wxid && p.IsDeleted != true &&
                            p.CreateTime >= fromUnixSeconds && p.CreateTime <= toUnixSeconds)
                .OrderBy(p => p.CreateTime, OrderByType.Desc)
                .ToList();
        }

        /// <summary>按日期（本地 00:00–23:59:59）取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByDate(DateTime date, bool refreshSNS = false)
        {
            var start = new DateTimeOffset(date.Date).ToUnixTimeSeconds();
            return GetSnsPostsByDate(start, start + 86399);
        }

        /// <summary>按时间区间取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByDate(DateTime from, DateTime to, bool refreshSNS = false)
            => GetSnsPostsByDate(new DateTimeOffset(from).ToUnixTimeSeconds(), new DateTimeOffset(to).ToUnixTimeSeconds());

        /// <summary>按发布者 username 取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByUserName(string userName)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatSnsPost>()
                .Where(p => p.FromWechatWxId == _wxid && p.IsDeleted != true && p.UserName == userName)
                .OrderBy(p => p.CreateTime, OrderByType.Desc)
                .ToList();
        }

        /// <summary>按发布者显示名取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByShowName(string showName)
        {
            EnsureEnabled();
            return _db.Queryable<WeChatSnsPost>()
                .Where(p => p.FromWechatWxId == _wxid && p.IsDeleted != true && p.NickName == showName)
                .OrderBy(p => p.CreateTime, OrderByType.Desc)
                .ToList();
        }

        /// <summary>执行自定义只读 SQL。只允许 SELECT / WITH ... SELECT，禁止分号后跟写操作。</summary>
        public DataTable ExecuteQuery(string sql, params SugarParameter[] parameters)
        {
            EnsureEnabled();
            DatabaseReadSqlGuard.EnsureReadOnly(sql);
            return _db.Ado.GetDataTable(sql, parameters);
        }

        /// <summary>
        /// 执行自定义只读 SQL，返回行字典。不会自动追加当前微信号条件。
        /// </summary>
        public IList<IDictionary<string, object>> Query(string sql, params SugarParameter[] parameters)
        {
            var table = ExecuteQuery(sql, parameters);
            var rows = new List<IDictionary<string, object>>();
            foreach (DataRow row in table.Rows)
            {
                var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (DataColumn column in table.Columns)
                    dict[column.ColumnName] = row[column] == DBNull.Value ? null : row[column];
                rows.Add(dict);
            }
            return rows;
        }

        /// <summary>执行自定义只读 SQL 并映射成实体。</summary>
        public List<T> Query<T>(string sql, params SugarParameter[] parameters)
        {
            EnsureEnabled();
            DatabaseReadSqlGuard.EnsureReadOnly(sql);
            return _db.Ado.SqlQuery<T>(sql, parameters);
        }

        private void EnsureEnabled()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DatabaseReadQuery));
            if (!_config.UseDatabaseRead)
                throw new InvalidOperationException(
                    "Database Read 未启用。请在 WeAutomation.Initialize 回调中设置 UseDatabaseRead = true。");
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _db.Dispose();
        }
    }
}
