using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using SqlSugar;
using WeAutoCommon.Configs;
using WeChatAuto.DataBase_SDK.Core;
using WeChatAuto.Models;
using WeChatAuto.Services;
using WeChatAuto.Utils;

namespace WeChatAuto.Components
{
    public partial class WeChatClient
    {
        private DatabaseReadEngine _hotSyncEngine;
        private CancellationTokenSource _hotSyncCts;
        private Task _hotSyncTask;
        private readonly TaskCompletionSource<bool> _hotSyncInitialTcs =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Database Read 查询入口。只在 <see cref="WeChatConfig.UseDatabaseRead"/> = true 后可用；
        /// 查询的是 SDK 同步到中间库的数据，不会访问微信原库。
        /// </summary>
        public DatabaseReadQuery Database { get; private set; }

        private DatabaseDirectQuery _directDatabase;

        /// <summary>
        /// 原生加密库直读入口：不依赖中间表，直接 SELECT staging 里的 SQLCipher 副本。
        /// <para>懒加载：没有密钥时不会阻断客户端初始化，只有真正调用本属性时才报错。</para>
        /// </summary>
        public DatabaseDirectQuery DirectDatabase
        {
            get
            {
                if (!IsDatabaseRouteEnabled || _hotSyncEngine == null)
                    return null;
                return _directDatabase ??= _hotSyncEngine.CreateDirectQuery(Alias, NickName);
            }
        }

        #region Database Read 查询转发

        /// <summary>当前账号 wxid，供 Database Read 做账号隔离；等价于 <see cref="Alias"/>。</summary>
        public string UserName => Alias;

        /// <summary>当前账号全部有效联系人。</summary>
        public List<WeChatContact> GetAllContacts() => RequireDatabase().GetAllContacts();

        /// <summary>按 username 精确获取联系人。</summary>
        public WeChatContact GetContact(string userName) => RequireDatabase().GetContact(userName);

        /// <summary>按关键字查找联系人。</summary>
        public List<WeChatContact> FindContacts(string keyword) => RequireDatabase().FindContacts(keyword);

        /// <summary>按 WxId 查找联系人。</summary>
        public List<WeChatContact> GetContactsByWxId(string wxid) => RequireDatabase().GetContactsByWxId(wxid);

        /// <summary>按昵称查找联系人。</summary>
        public List<WeChatContact> GetContactsByNickName(string nickName) => RequireDatabase().GetContactsByNickName(nickName);

        /// <summary>按备注查找联系人。</summary>
        public List<WeChatContact> GetContactsByRemark(string remark) => RequireDatabase().GetContactsByRemark(remark);

        /// <summary>按显示名查找联系人。</summary>
        public WeChatContact GetContactWithShowName(string showName) => RequireDatabase().GetContactWithShowName(showName);

        /// <summary>按显示名查找全部重名联系人。</summary>
        public List<WeChatContact> GetContactsWithShowName(string showName) => RequireDatabase().GetContactsWithShowName(showName);

        /// <summary>当前账号的群列表。</summary>
        public List<WeChatContact> GetAllChatRooms() => RequireDatabase().GetAllChatRooms();

        /// <summary>按群名关键字 / 类型筛选群。</summary>
        public List<WeChatContact> GetChatRooms(string keyword = null, int? localType = null)
            => RequireDatabase().GetChatRooms(keyword, localType);

        /// <summary>按联系人类型筛选群。</summary>
        public List<WeChatContact> GetChatRoomsByLocalType(int localType) => RequireDatabase().GetChatRoomsByLocalType(localType);

        /// <summary>按显示名获取群。</summary>
        public WeChatContact GetChatRoomWithShowName(string showName) => RequireDatabase().GetChatRoomWithShowName(showName);

        /// <summary>获取群成员。</summary>
        public List<WeChatChatRoomMember> GetRoomMembers(string roomUsername) => RequireDatabase().GetRoomMembers(roomUsername);

        /// <summary>按会话获取聊天记录。</summary>
        public List<WeChatMessage> GetChatMessages(string chatUsername, int take = 100, long beforeSortSeq = 0)
            => RequireDatabase().GetChatMessages(chatUsername, take, beforeSortSeq);

        /// <summary>最近消息。</summary>
        public List<WeChatMessage> GetRecentChatMessages(int take = 100) => RequireDatabase().GetRecentChatMessages(take);

        /// <summary>指定会话的最近消息。</summary>
        public List<WeChatMessage> GetRecentChatMessages(string chatUsername, int take = 100)
            => RequireDatabase().GetRecentChatMessages(chatUsername, take);

        /// <summary>水位之后的新消息。</summary>
        public List<WeChatMessage> GetNewMessages(long afterSortSeq, int take = 1000)
            => RequireDatabase().GetNewMessages(afterSortSeq, take);

        /// <summary>取指定 Unix 秒之后的消息。</summary>
        public List<WeChatMessage> GetMessagesSince(long sinceUnixSeconds, int take = 1000)
            => RequireDatabase().GetMessagesSince(sinceUnixSeconds, take);

        /// <summary>按时间区间取消息。</summary>
        public List<WeChatMessage> GetMessagesByTime(long fromUnixSeconds, long toUnixSeconds, int take = 1000)
            => RequireDatabase().GetMessagesByTime(fromUnixSeconds, toUnixSeconds, take);

        /// <summary>当前账号最大 SortSeq。</summary>
        public long GetMaxSortSeq() => RequireDatabase().GetMaxSortSeq();

        /// <summary>按关键词搜索消息。</summary>
        public List<WeChatMessage> SearchMessages(string keyword, int take = 100)
            => RequireDatabase().SearchMessages(keyword, take);

        /// <summary>在指定会话内搜索消息。</summary>
        public List<WeChatMessage> SearchMessages(string keyword, string chatUsername, int take = 100)
            => RequireDatabase().SearchMessages(keyword, chatUsername, take);

        /// <summary>搜索全部匹配消息。</summary>
        public List<WeChatMessage> SearchAllMessages(string keyword) => RequireDatabase().SearchAllMessages(keyword);

        /// <summary>最近朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPosts(int take = 100) => RequireDatabase().GetSnsPosts(take);

        /// <summary>最近朋友圈动态（兼容旧签名）。</summary>
        public List<WeChatSnsPost> GetSnsPosts(int take, bool refreshSNS) => RequireDatabase().GetSnsPosts(take, refreshSNS);

        /// <summary>按 tid 获取朋友圈动态。</summary>
        public WeChatSnsPost GetSnsPost(long tid) => RequireDatabase().GetSnsPost(tid);

        /// <summary>按 Unix 秒时间范围获取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByDate(long fromUnixSeconds, long toUnixSeconds)
            => RequireDatabase().GetSnsPostsByDate(fromUnixSeconds, toUnixSeconds);

        /// <summary>按日期获取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByDate(DateTime date, bool refreshSNS = false)
            => RequireDatabase().GetSnsPostsByDate(date, refreshSNS);

        /// <summary>按时间区间获取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByDate(DateTime from, DateTime to, bool refreshSNS = false)
            => RequireDatabase().GetSnsPostsByDate(from, to, refreshSNS);

        /// <summary>按发布者 username 获取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByUserName(string userName) => RequireDatabase().GetSnsPostsByUserName(userName);

        /// <summary>按发布者显示名获取朋友圈动态。</summary>
        public List<WeChatSnsPost> GetSnsPostsByShowName(string showName) => RequireDatabase().GetSnsPostsByShowName(showName);

        /// <summary>执行自定义只读 SQL。</summary>
        public DataTable ExecuteQuery(string sql, params SugarParameter[] parameters)
            => RequireDatabase().ExecuteQuery(sql, parameters);

        /// <summary>执行自定义只读 SQL，返回行字典。</summary>
        public IList<IDictionary<string, object>> Query(string sql, params SugarParameter[] parameters)
            => RequireDatabase().Query(sql, parameters);

        /// <summary>执行自定义只读 SQL 并映射成实体。</summary>
        public List<T> Query<T>(string sql, params SugarParameter[] parameters)
            => RequireDatabase().Query<T>(sql, parameters);

        /// <summary>
        /// 自动识别微信存储位置（设置 → 账号与存储 → 存储位置对应的目录）。
        /// 优先用显式配置 / 缓存 / 注册表 / 常见目录，找到后写回 wechatkey.dat。
        /// </summary>
        public Task<string> GetWeChatStorageRootByAutomation()
        {
            var root = WeChatStorageRootResolver.Resolve(WeAutomation.Config, Alias, msg => _logger.Warn(msg));
            return Task.FromResult(root);
        }

        /// <summary>获取当前生效的微信存储位置；没有识别到时返回空串。</summary>
        public string GetWeChatStorageRoot()
        {
            if (!string.IsNullOrWhiteSpace(WeAutomation.Config.WeChatStorageRoot))
                return WeAutomation.Config.WeChatStorageRoot;
            return WeChatStorageRootResolver.Resolve(WeAutomation.Config, Alias, msg => _logger.Warn(msg));
        }

        private DatabaseReadQuery RequireDatabase()
            => Database ?? throw new InvalidOperationException(
                "Database Read 尚未启用。请在 WeAutomation.Initialize 中设置 UseDatabaseRead = true，并等待客户端初始化完成。");

        #endregion

        private void _StartHotSyncEngine()
        {
            if (!IsDatabaseRouteEnabled || _hotSyncEngine != null)
                return;

            var config = WeAutomation.Config;
            if (string.IsNullOrWhiteSpace(config.WeChatStorageRoot))
                WeChatStorageRootResolver.Resolve(config, Alias, msg => _logger.Warn(msg));

            _hotSyncEngine = new DatabaseReadEngine(config, Alias, msg => _logger.Warn(msg));
            Database = new DatabaseReadQuery(config, Alias, _hotSyncEngine);
            _hotSyncCts = new CancellationTokenSource();
            _hotSyncTask = Task.Run(() => RunHotSyncLoopAsync(_hotSyncCts.Token));
        }

        private async Task RunHotSyncLoopAsync(CancellationToken cancellationToken)
        {
            var interval = Math.Max(1.0, WeAutomation.Config.HotSyncIntervalSeconds);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _hotSyncEngine.SyncOnceAsync(Alias, NickName, cancellationToken).ConfigureAwait(false);
                    _hotSyncInitialTcs.TrySetResult(true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.Warn($"hot-sync 同步失败：{ex.Message}");
                    _hotSyncInitialTcs.TrySetException(ex);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>
        /// 等待本账号首轮 Database Read 同步结束。纯 UI Automation 路线会立即返回。
        /// </summary>
        public async Task WaitInitialHotSyncAsync(TimeSpan timeout)
        {
            if (!IsDatabaseRouteEnabled)
                return;

            if (_hotSyncEngine == null)
                _StartHotSyncEngine();
            if (_hotSyncTask == null)
                return;

            await _hotSyncInitialTcs.Task.WaitAsync(timeout).ConfigureAwait(false);
        }

        /// <summary>同步等待首轮 Database Read 同步结束。</summary>
        public void WaitInitialHotSync(int timeoutSeconds = 300)
            => WaitInitialHotSyncAsync(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)))
                .ConfigureAwait(false).GetAwaiter().GetResult();

        private void _StopHotSyncEngine()
        {
            try
            {
                _hotSyncCts?.Cancel();
                if (_hotSyncTask != null && !_hotSyncTask.IsCompleted)
                    _hotSyncTask.Wait(TimeSpan.FromSeconds(3));
            }
            catch (AggregateException) { }
            catch (Exception) { }
            finally
            {
                _hotSyncCts?.Dispose();
                _hotSyncCts = null;
                Database?.Dispose();
                Database = null;
                _directDatabase = null;
                _hotSyncEngine = null;
                _hotSyncTask = null;
            }
        }
    }
}
