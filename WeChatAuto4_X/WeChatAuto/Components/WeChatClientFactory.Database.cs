using System;
using System.Collections.Generic;
using System.Linq;
using WeChatAuto.Models;

namespace WeChatAuto.Components
{
    public partial class WeChatClientFactory
    {
        /// <summary>
        /// 按昵称、wxid 或 UserName 定位客户端。
        /// </summary>
        public WeChatClient ResolveClient(string clientId)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                return null;

            var clients = GetWeChatClientList();
            if (clients.TryGetValue(clientId, out var client))
                return client;

            return clients.Values.FirstOrDefault(c =>
                string.Equals(c.Alias, clientId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.UserName, clientId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>跨全部账号按关键词搜索消息。</summary>
        public List<WeChatMessage> SearchAllMessages(string keyword, int take = 100)
        {
            return GetWeChatClientList().Values
                .Where(c => c.Database != null)
                .SelectMany(c => c.Database.SearchMessages(keyword, take))
                .OrderByDescending(m => m.SortSeq)
                .Take(Math.Max(1, take))
                .ToList();
        }

        /// <summary>跨全部账号按关键词查找联系人。</summary>
        public List<WeChatContact> FindContactsAcrossAccounts(string keyword)
        {
            return GetWeChatClientList().Values
                .Where(c => c.Database != null)
                .SelectMany(c => c.Database.FindContacts(keyword))
                .OrderBy(c => c.FromWechatWxId)
                .ThenBy(c => c.UserName)
                .ToList();
        }

        /// <summary>跨全部账号按水位拉取新消息。</summary>
        public List<WeChatMessage> GetNewMessagesAcrossAccounts(long afterSortSeq, int take = 1000)
        {
            return GetWeChatClientList().Values
                .Where(c => c.Database != null)
                .SelectMany(c => c.Database.GetNewMessages(afterSortSeq, take))
                .OrderBy(m => m.SortSeq)
                .Take(Math.Max(1, take))
                .ToList();
        }

        /// <summary>获取每个账号当前的最大 SortSeq，供 SSE hello / 断线补拉使用。</summary>
        public Dictionary<string, long> GetMaxSortSeqByAccount()
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in GetWeChatClientList())
            {
                if (pair.Value.Database == null)
                    continue;
                result[pair.Value.UserName] = pair.Value.Database.GetMaxSortSeq();
            }
            return result;
        }
    }
}
