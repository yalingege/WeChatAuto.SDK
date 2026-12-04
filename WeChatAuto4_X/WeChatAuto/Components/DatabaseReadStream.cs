using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using WeChatAuto.Models;

namespace WeChatAuto.Components
{
    /// <summary>
    /// Database Read 新消息事件源。
    /// <para>热同步每轮把真正新增的消息发布给所有订阅者，SSE / WebHook / 自定义消费者可各自订阅；
    /// 推送只是“门铃”，消费者断线后仍应用 <c>GetNewMessages(afterSortSeq)</c> 按 cursor 补拉。</para>
    /// </summary>
    public static class DatabaseReadStream
    {
        private static readonly object Sync = new object();
        private static readonly List<Channel<WeChatMessage>> Subscribers = new List<Channel<WeChatMessage>>();

        /// <summary>
        /// 创建一个独立订阅端。每个订阅端都会收到同一条新消息；取消 <paramref name="cancellationToken"/> 时自动退订。
        /// </summary>
        public static ChannelReader<WeChatMessage> Subscribe(CancellationToken cancellationToken = default)
        {
            var channel = Channel.CreateUnbounded<WeChatMessage>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

            lock (Sync)
                Subscribers.Add(channel);

            if (cancellationToken.CanBeCanceled)
            {
                cancellationToken.Register(() =>
                {
                    lock (Sync)
                        Subscribers.Remove(channel);
                    channel.Writer.TryComplete();
                });
            }

            return channel.Reader;
        }

        /// <summary>同步引擎内部发布新增消息；没有订阅者时直接丢弃。</summary>
        internal static void Publish(IEnumerable<WeChatMessage> messages)
        {
            if (messages == null)
                return;

            Channel<WeChatMessage>[] subscribers;
            lock (Sync)
                subscribers = Subscribers.ToArray();

            if (subscribers.Length == 0)
                return;

            foreach (var message in messages)
                foreach (var channel in subscribers)
                    channel.Writer.TryWrite(message);
        }
    }
}
