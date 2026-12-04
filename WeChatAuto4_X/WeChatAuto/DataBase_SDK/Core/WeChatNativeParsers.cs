using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WxDecryptNet.Sdk.Core;
using WeChatAuto.Models;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// 把微信原生库里的数据解析成 7 张中间表的实体。
    /// 这里只做只读解析；UPSERT / 水位 / 软删除由 <see cref="DatabaseReadEngine"/> 负责。
    /// </summary>
    internal static class WeChatNativeParsers
    {
        public static Dictionary<string, string> ReadContactLabelNames(WeChatCipherSource source)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!source.HasTable("contact_label"))
                return result;

            source.ExecuteReader("SELECT * FROM \"contact_label\";", reader =>
            {
                var id = WeChatCipherSource.Int64(reader, "label_id");
                if (id == 0)
                    id = WeChatCipherSource.Int64(reader, "id");
                var name = WeChatCipherSource.Text(reader, "label_name");
                if (string.IsNullOrEmpty(name))
                    name = WeChatCipherSource.Text(reader, "name");
                if (id != 0 && !string.IsNullOrEmpty(name))
                    result[id.ToString(CultureInfo.InvariantCulture)] = name;
            });
            return result;
        }

        public static List<WeChatContact> ReadContacts(
            WeChatCipherSource source,
            string fromNick,
            string fromWxid,
            IReadOnlyDictionary<string, string> labelNames)
        {
            var result = new List<WeChatContact>();
            if (!source.HasTable("contact"))
                return result;

            source.ExecuteReader("SELECT * FROM \"contact\";", reader =>
            {
                var userName = WeChatCipherSource.Text(reader, "username");
                if (string.IsNullOrWhiteSpace(userName))
                    return;

                var extra = WeChatProtoBuf.Parse(WeChatCipherSource.Blob(reader, "extra_buffer"));
                var country = WeChatProtoBuf.GetUtf8(extra, 5);
                var province = WeChatProtoBuf.GetUtf8(extra, 6);
                var city = WeChatProtoBuf.GetUtf8(extra, 7);
                var labelIds = WeChatProtoBuf.GetVarints(extra, 30);
                var labels = string.Join(",", labelIds
                    .Select(id => labelNames.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var n) ? n : string.Empty)
                    .Where(n => !string.IsNullOrWhiteSpace(n)));

                result.Add(new WeChatContact
                {
                    FromWechat = fromNick,
                    FromWechatWxId = fromWxid,
                    WxContactId = (int)WeChatCipherSource.Int64(reader, "id"),
                    LocalType = WeChatCipherSource.Int32(reader, "local_type"),
                    UserName = userName,
                    NickName = WeChatCipherSource.Text(reader, "nick_name"),
                    Alias = WeChatCipherSource.Text(reader, "alias"),
                    Remark = WeChatCipherSource.Text(reader, "remark"),
                    BigHeadUrl = WeChatCipherSource.Text(reader, "big_head_url"),
                    SmallHeadUrl = WeChatCipherSource.Text(reader, "small_head_url"),
                    Country = country,
                    Province = string.IsNullOrWhiteSpace(province) ? province : WxRegionNames.ProvinceToChinese(country, province),
                    City = string.IsNullOrWhiteSpace(city) ? city : WxRegionNames.CityToChinese(country, province, city),
                    Labels = labels,
                    Gender = (int)WeChatProtoBuf.GetVarint(extra, 2),
                    SourceScene = (int)WeChatProtoBuf.GetVarint(extra, 8),
                    Source = TranslateSource((int)WeChatProtoBuf.GetVarint(extra, 8)),
                    AddTime = (long)WeChatProtoBuf.GetVarint(extra, 41),
                    DeleteFlag = WeChatCipherSource.Int32(reader, "delete_flag")
                });
            });
            return result;
        }

        public static List<WeChatChatRoomMember> ReadChatRoomMembers(
            WeChatCipherSource source,
            string fromNick,
            string fromWxid)
        {
            var result = new List<WeChatChatRoomMember>();
            if (!source.HasTable("chat_room"))
                return result;

            source.ExecuteReader("SELECT * FROM \"chat_room\";", reader =>
            {
                var room = WeChatCipherSource.Text(reader, "username");
                if (string.IsNullOrWhiteSpace(room))
                    room = WeChatCipherSource.Text(reader, "chat_room_username");
                if (string.IsNullOrWhiteSpace(room))
                    return;

                var owner = WeChatCipherSource.Text(reader, "owner");
                var fields = WeChatProtoBuf.Parse(WeChatCipherSource.Blob(reader, "ext_buffer"));
                foreach (var member in WeChatProtoBuf.GetMessages(fields, 2))
                {
                    var memberName = WeChatProtoBuf.GetUtf8(member, 1);
                    if (string.IsNullOrWhiteSpace(memberName))
                        continue;
                    result.Add(new WeChatChatRoomMember
                    {
                        FromWechat = fromNick,
                        FromWechatWxId = fromWxid,
                        RoomUsername = room,
                        Owner = owner,
                        MemberUsername = memberName,
                        GroupNickname = WeChatProtoBuf.GetUtf8(member, 2),
                        Flag = (long)WeChatProtoBuf.GetVarint(member, 3),
                        Inviter = WeChatProtoBuf.GetUtf8(member, 4)
                    });
                }
            });
            return result;
        }

        public static List<WeChatMessage> ReadMessages(
            WeChatCipherSource source,
            int shard,
            string fromNick,
            string fromWxid,
            IEnumerable<string> knownUsernames,
            long watermark,
            int firstRunDays,
            out long maxSortSeq)
        {
            var result = new List<WeChatMessage>();
            maxSortSeq = 0;
            if (!source.HasTable("Name2Id"))
                return result;

            var hashToUser = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var senderMap = new Dictionary<long, string>();
            foreach (var name in knownUsernames ?? Enumerable.Empty<string>())
                if (!string.IsNullOrWhiteSpace(name))
                    hashToUser[Hash(name)] = name;

            source.ExecuteReader("SELECT rowid, user_name FROM \"Name2Id\";", reader =>
            {
                var name = WeChatCipherSource.Text(reader, "user_name");
                var rowid = WeChatCipherSource.Int64(reader, "rowid");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    hashToUser[Hash(name)] = name;
                    senderMap[rowid] = name;
                }
            });

            var cutoff = firstRunDays > 0
                ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)firstRunDays * 86400
                : long.MinValue;

            foreach (var table in source.GetTables().Where(t => t.StartsWith("Msg_", StringComparison.OrdinalIgnoreCase)))
            {
                var hash = table.Substring(4);
                hashToUser.TryGetValue(hash, out var chatUser);
                chatUser ??= string.Empty;

                var tableMax = TryGetMaxSequence(source, table, out var sequenceColumn);
                if (tableMax > maxSortSeq)
                    maxSortSeq = tableMax;

                string where;
                if (watermark > 0 && !string.IsNullOrEmpty(sequenceColumn))
                    where = WeChatCipherSource.Quote(sequenceColumn) + " > " + watermark.ToString(CultureInfo.InvariantCulture);
                else if (firstRunDays > 0)
                    where = "\"create_time\" >= " + cutoff.ToString(CultureInfo.InvariantCulture);
                else
                    where = "0";

                source.ExecuteReader(
                    "SELECT * FROM " + WeChatCipherSource.Quote(table) + " WHERE " + where + ";",
                    reader =>
                    {
                        var row = new WeChatMessage
                        {
                            FromWechat = fromNick,
                            FromWechatWxId = fromWxid,
                            ChatUsername = chatUser,
                            Shard = shard,
                            LocalId = WeChatCipherSource.Int64(reader, "local_id"),
                            ServerId = WeChatCipherSource.Int64(reader, "server_id"),
                            SortSeq = WeChatCipherSource.Int64(reader, "sort_seq"),
                            MsgCreateTime = WeChatCipherSource.Int64(reader, "create_time"),
                            Status = WeChatCipherSource.Int32(reader, "status")
                        };

                        var senderId = WeChatCipherSource.Int64(reader, "real_sender_id");
                        if (senderMap.TryGetValue(senderId, out var sender))
                            row.SenderWxId = sender;
                        row.IsSelf = !string.IsNullOrEmpty(row.SenderWxId) &&
                                     string.Equals(row.SenderWxId, fromWxid, StringComparison.OrdinalIgnoreCase);

                        row.LocalType = WeChatCipherSource.Int64(reader, "local_type");
                        var rawContent = WeChatCipherSource.ReadMessageContent(reader);
                        FillMessageContent(row, rawContent);
                        result.Add(row);
                    });
            }

            return result;
        }

        public static List<WeChatSnsPost> ReadSnsPosts(
            WeChatCipherSource source,
            string fromNick,
            string fromWxid,
            IReadOnlyDictionary<string, string> displayNames,
            int firstRunDays,
            out HashSet<long> seenTids)
        {
            var result = new List<WeChatSnsPost>();
            var seen = new HashSet<long>();
            if (!source.HasTable("SnsTimeLine"))
            {
                seenTids = seen;
                return result;
            }

            var cutoff = firstRunDays <= 0
                ? long.MinValue
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)firstRunDays * 86400;

            source.ExecuteReader("SELECT * FROM \"SnsTimeLine\";", reader =>
            {
                var tid = WeChatCipherSource.Int64(reader, "tid");
                if (tid == 0)
                    return;

                var createTime = WeChatCipherSource.Int64(reader, "create_time");
                var content = WeChatCipherSource.ReadText(reader, "content");
                if (firstRunDays > 0 && createTime < cutoff)
                    return;

                seen.Add(tid);
                var post = ParseSnsPost(content, fromNick, fromWxid, displayNames);
                post.Tid = tid;
                post.TidUnsigned = unchecked((ulong)tid).ToString(CultureInfo.InvariantCulture);
                if (post.CreateTime == 0)
                    post.CreateTime = createTime;
                result.Add(post);
            });
            seenTids = seen;
            return result;
        }

        public static void FillSnsRelations(
            WeChatSnsPost post,
            string content,
            IReadOnlyDictionary<string, string> displayNames,
            out List<WeChatSnsLike> likes,
            out List<WeChatSnsComment> comments,
            out List<WeChatSnsMedia> media)
        {
            likes = new List<WeChatSnsLike>();
            comments = new List<WeChatSnsComment>();
            media = new List<WeChatSnsMedia>();
            if (string.IsNullOrWhiteSpace(content))
                return;

            XDocument doc;
            try { doc = XDocument.Parse(content); }
            catch { return; }
            var root = doc.Root;
            if (root == null)
                return;

            string unsignedTid = post.TidUnsigned;

            var likeList = Descendant(root, "like_user_list");
            if (likeList != null)
            {
                foreach (var item in likeList.Elements())
                {
                    var userName = Value(item, "username");
                    if (string.IsNullOrWhiteSpace(userName))
                        continue;
                    likes.Add(new WeChatSnsLike
                    {
                        FromWechat = post.FromWechat,
                        FromWechatWxId = post.FromWechatWxId,
                        Tid = post.Tid,
                        TidUnsigned = unsignedTid,
                        CommentId = Long(Value(item, "comment_id")),
                        UserName = userName,
                        NickName = ResolveName(displayNames, userName, Value(item, "nickname")),
                        CreateTime = Long(Value(item, "create_time")),
                        CommentFlag = Long(Value(item, "comment_flag"))
                    });
                }
            }

            var commentList = Descendant(root, "comment_user_list");
            if (commentList != null)
            {
                foreach (var item in commentList.Elements())
                {
                    var userName = Value(item, "username");
                    if (string.IsNullOrWhiteSpace(userName))
                        continue;
                    comments.Add(new WeChatSnsComment
                    {
                        FromWechat = post.FromWechat,
                        FromWechatWxId = post.FromWechatWxId,
                        Tid = post.Tid,
                        TidUnsigned = unsignedTid,
                        CommentId = Long(Value(item, "comment_id")),
                        UserName = userName,
                        NickName = ResolveName(displayNames, userName, Value(item, "nickname")),
                        ToUserName = Value(item, "to_username"),
                        ToNickName = ResolveName(displayNames, Value(item, "to_username"), Value(item, "to_nickname")),
                        Content = Value(item, "content"),
                        Type = (int)Long(Value(item, "type"), 2),
                        CreateTime = Long(Value(item, "create_time")),
                        RefCommentId = Long(Value(item, "ref_comment_id")),
                        RefUserName = Value(item, "ref_username"),
                        CommentFlag = Long(Value(item, "comment_flag")),
                        IsDeleted = (int)Long(Value(item, "b_deleted"))
                    });
                }
            }

            if (post.FinderKind > 0)
                return;

            var mediaList = Descendant(root, "mediaList");
            if (mediaList == null)
                return;
            int idx = 0;
            foreach (var item in mediaList.Elements().Where(e => string.Equals(e.Name.LocalName, "media", StringComparison.OrdinalIgnoreCase)))
            {
                var url = Child(item, "url");
                var thumb = Child(item, "thumb");
                var size = Child(item, "size");
                var enc = Child(item, "enc");
                media.Add(new WeChatSnsMedia
                {
                    FromWechat = post.FromWechat,
                    FromWechatWxId = post.FromWechatWxId,
                    Tid = post.Tid,
                    TidUnsigned = unsignedTid,
                    Idx = idx++,
                    MediaId = Value(item, "id"),
                    MediaType = (int)Long(Value(item, "type")),
                    SubType = (int)Long(Value(item, "sub_type")),
                    Title = Value(item, "title"),
                    Description = Value(item, "description"),
                    Url = url?.Value ?? string.Empty,
                    UrlMd5 = url?.Attribute("md5")?.Value ?? string.Empty,
                    VideoMd5 = url?.Attribute("videomd5")?.Value ?? string.Empty,
                    UrlToken = url?.Attribute("token")?.Value ?? string.Empty,
                    UrlKey = url?.Attribute("key")?.Value ?? string.Empty,
                    ThumbUrl = thumb?.Value ?? string.Empty,
                    ThumbToken = thumb?.Attribute("token")?.Value ?? string.Empty,
                    LowBandUrl = Value(item, "lowBandUrl"),
                    UhdUrl = Value(item, "uhd"),
                    Width = (int)Long(size?.Attribute("width")?.Value),
                    Height = (int)Long(size?.Attribute("height")?.Value),
                    FileSize = Long(size?.Attribute("totalSize")?.Value),
                    VideoDuration = Double(Value(item, "videoDuration")),
                    IsLivePhoto = Child(item, "LivePhoto") != null,
                    VideoKey = enc?.Attribute("key")?.Value ?? string.Empty
                });
            }
        }

        private static WeChatSnsPost ParseSnsPost(
            string content,
            string fromNick,
            string fromWxid,
            IReadOnlyDictionary<string, string> displayNames)
        {
            var post = new WeChatSnsPost
            {
                FromWechat = fromNick,
                FromWechatWxId = fromWxid,
                Content = content ?? string.Empty,
                ContentHash = string.IsNullOrEmpty(content)
                    ? string.Empty
                    : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant()
            };
            if (string.IsNullOrWhiteSpace(content))
                return post;

            XDocument doc;
            try { doc = XDocument.Parse(content); }
            catch { return post; }
            var root = doc.Root;
            if (root == null)
                return post;

            post.UserName = Value(root, "username");
            var sourceNick = Value(root, "nickname");
            post.NickName = ResolveName(displayNames, post.UserName, sourceNick);
            post.CreateTime = Long(Value(root, "createTime"));
            post.ContentDesc = Value(root, "contentDesc");
            post.LikeFlag = (int)Long(Value(root, "like_flag"));
            post.SourceUserName = Value(root, "sourceUserName");
            post.SourceNickName = Value(root, "sourceNickName");
            post.PublicUserName = Value(root, "publicUserName");
            post.PublicBrandContactType = (int)Long(Value(root, "publicBrandContactType"));
            post.IsPrivate = Long(Value(root, "private")) != 0;
            post.IsTop = Long(Value(root, "isTop")) != 0;
            post.SightFolded = Long(Value(root, "sightFolded")) != 0;
            post.ShowFlag = (int)Long(Value(root, "showFlag"));

            var contentObject = Descendant(root, "ContentObject");
            if (contentObject != null)
            {
                post.ContentType = (int)Long(Value(contentObject, "type"));
                post.Title = Value(contentObject, "title");
                post.Description = Value(contentObject, "description");
                post.ContentUrl = Value(contentObject, "contentUrl");
                var location = Child(contentObject, "location");
                post.PoiCity = location?.Attribute("city")?.Value ?? string.Empty;
                post.LocationLatitude = Double(location?.Attribute("latitude")?.Value);
                post.LocationLongitude = Double(location?.Attribute("longitude")?.Value);

                var mediaList = Child(contentObject, "mediaList");
                if (mediaList != null)
                    post.MediaCount = mediaList.Elements().Count(e => string.Equals(e.Name.LocalName, "media", StringComparison.OrdinalIgnoreCase));

                var finderFeed = Child(contentObject, "finderFeed");
                var finderLive = Child(contentObject, "finderLive");
                if (finderFeed != null)
                {
                    post.FinderKind = 1;
                    post.FinderId = Value(finderFeed, "objectId");
                    post.FinderNickName = Value(finderFeed, "nickname");
                    post.FinderUsername = Value(finderFeed, "username");
                    post.FinderDesc = Value(finderFeed, "description");
                    post.FinderNonceId = Value(finderFeed, "objectNonceId");
                    var fm = Descendant(finderFeed, "media");
                    post.FinderUrl = fm == null ? string.Empty : Value(fm, "url");
                    post.FinderCoverUrl = fm == null ? string.Empty : Value(fm, "thumbUrl");
                }
                else if (finderLive != null)
                {
                    post.FinderKind = 2;
                    post.FinderId = Value(finderLive, "finderLiveID");
                    post.FinderNickName = Value(finderLive, "nickname");
                    post.FinderUsername = Value(finderLive, "username");
                    post.FinderDesc = Value(finderLive, "description");
                    var cover = Descendant(finderLive, "coverUrl");
                    post.FinderCoverUrl = cover?.Value ?? string.Empty;
                }
            }

            var likeList = Descendant(root, "like_user_list");
            if (likeList != null)
                post.LikeCount = likeList.Elements().Count();
            var commentList = Descendant(root, "comment_user_list");
            if (commentList != null)
                post.CommentCount = commentList.Elements().Count();
            return post;
        }

        private static void FillMessageContent(WeChatMessage row, string rawContent)
        {
            if (string.IsNullOrWhiteSpace(rawContent))
            {
                row.Content = string.Empty;
                row.MessageType = string.Empty;
                return;
            }

            var content = StripSenderPrefix(rawContent);
            long baseType = (long)(uint)row.LocalType;
            row.MessageType = GetMessageTypeName(baseType);

            switch (baseType)
            {
                case 1:
                    row.Content = content;
                    return;
                case 3:
                    row.Content = "[图片]";
                    return;
                case 34:
                    row.Content = "[语音]";
                    return;
                case 43:
                    row.Content = "[视频]";
                    return;
                case 47:
                    row.Content = "[表情]" + ExtractTag(content, "emoji", "msg");
                    return;
                case 48:
                    row.Content = ExtractTag(content, "location", "poiname") is string loc && !string.IsNullOrEmpty(loc)
                        ? "[位置] " + loc
                        : "[位置]";
                    return;
                case 49:
                case 57:
                    FillAppMessage(row, content);
                    return;
                case 42:
                    row.Content = "[名片] " + ExtractTag(content, "nickname");
                    return;
                case 10000:
                case 10002:
                    row.Content = content;
                    return;
                default:
                    row.Content = content.StartsWith("<", StringComparison.Ordinal) ? string.Empty : content;
                    return;
            }
        }

        private static void FillAppMessage(WeChatMessage row, string xml)
        {
            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch { row.Content = "[链接]"; return; }

            var root = doc.Root;
            var appmsg = root == null ? null : Descendant(root, "appmsg") ?? (string.Equals(root.Name.LocalName, "appmsg", StringComparison.OrdinalIgnoreCase) ? root : null);
            if (appmsg == null)
            {
                row.Content = "[链接]";
                return;
            }

            int appType = (int)Long(Value(appmsg, "type"));
            var title = Value(appmsg, "title");
            var description = Value(appmsg, "des");
            var url = Value(appmsg, "url");

            var refer = Descendant(appmsg, "refermsg");
            if (refer != null)
            {
                row.QuoteUsername = Value(refer, "fromusr");
                row.QuoteTitle = Value(refer, "displayname");
                row.QuoteType = Value(refer, "type");
                row.QuoteServerId = Value(refer, "svrid");
                row.QuoteThumbUrl = Value(refer, "thumburl");
                row.QuoteVoiceLength = (int?)NullableLong(Value(refer, "voicelength"));
                row.QuoteContent = ConvertReferContent((int)Long(Value(refer, "type")), Value(refer, "content"));
                row.Content = string.IsNullOrWhiteSpace(title) ? row.QuoteContent : title;
                row.MessageType = "引用消息";
                return;
            }

            switch (appType)
            {
                case 6:
                    row.Content = "[文件] " + title;
                    row.MessageType = "文件";
                    break;
                case 19:
                    row.RecordItem = xml;
                    row.Content = string.IsNullOrWhiteSpace(title) ? "[聊天记录]" : title;
                    row.MessageType = "聊天记录";
                    break;
                case 1:
                    row.Content = string.IsNullOrWhiteSpace(url) ? "[链接] " + title : "[链接] " + title + "\n" + url;
                    row.MessageType = "链接";
                    break;
                default:
                    row.Content = string.IsNullOrWhiteSpace(title) ? "[链接]" : "[链接] " + title;
                    if (!string.IsNullOrWhiteSpace(url))
                        row.Content += "\n" + url;
                    row.MessageType = "其他";
                    break;
            }
        }

        private static string ConvertReferContent(int type, string content)
        {
            switch (type)
            {
                case 3: return "[图片]";
                case 34: return "[语音]";
                case 43: return "[视频]";
                case 47: return "[表情]";
                case 48: return "[位置]";
                default: return content ?? string.Empty;
            }
        }

        private static string StripSenderPrefix(string content)
        {
            int newline = content.IndexOf('\n');
            if (newline <= 0 || newline > 200)
                return content;
            var head = content.Substring(0, newline);
            if (head.Contains(":") && !head.Contains("<") && !head.Contains(" "))
                return content.Substring(newline + 1);
            return content;
        }

        private static string GetMessageTypeName(long baseType)
        {
            switch (baseType)
            {
                case 1: return "文字";
                case 3: return "图片";
                case 34: return "语音";
                case 42: return "个人名片";
                case 43: return "视频";
                case 47: return "动画表情";
                case 48: return "位置";
                case 49: return "链接";
                case 50: return "语音通话";
                case 57: return "引用消息";
                case 10000: return "系统";
                case 10002: return "撤回消息";
                default: return string.Empty;
            }
        }

        private static long TryGetMaxSequence(WeChatCipherSource source, string table, out string sequenceColumn)
        {
            try
            {
                var value = source.ExecuteScalar("SELECT MAX(\"sort_seq\") FROM " + WeChatCipherSource.Quote(table) + ";");
                sequenceColumn = "sort_seq";
                return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
            }
            catch
            {
                sequenceColumn = "local_id";
                try
                {
                    var value = source.ExecuteScalar("SELECT MAX(\"local_id\") FROM " + WeChatCipherSource.Quote(table) + ";");
                    return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value);
                }
                catch
                {
                    return 0;
                }
            }
        }

        private static string TranslateSource(int scene)
        {
            switch (scene)
            {
                case 1: return "通过QQ号添加";
                case 3: return "通过微信号添加";
                case 6: return "通过手机号添加";
                case 10: return "通过名片添加";
                case 14: return "通过群聊添加";
                case 15: return "通过搜索手机号添加";
                case 17: return "通过名片分享添加";
                case 30: return "通过扫一扫添加";
                case 0: return string.Empty;
                default: return "场景码 " + scene.ToString(CultureInfo.InvariantCulture);
            }
        }

        private static string Hash(string value)
            => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        private static string ResolveName(IReadOnlyDictionary<string, string> names, string userName, string fallback)
        {
            if (!string.IsNullOrWhiteSpace(userName) && names != null && names.TryGetValue(userName, out var name) && !string.IsNullOrWhiteSpace(name))
                return name;
            return fallback ?? string.Empty;
        }

        private static XElement Child(XElement parent, params string[] names)
        {
            if (parent == null)
                return null;
            foreach (var name in names)
            {
                var found = parent.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
                if (found != null)
                    return found;
            }
            return null;
        }

        private static XElement Descendant(XElement root, string name)
            => root?.Descendants().FirstOrDefault(e => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));

        private static string Value(XElement element, string name)
        {
            var child = Child(element, name);
            if (child != null)
                return child.Value ?? string.Empty;
            var attr = element?.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
            return attr?.Value ?? string.Empty;
        }

        private static string ExtractTag(string xml, params string[] names)
        {
            if (string.IsNullOrWhiteSpace(xml))
                return string.Empty;
            try
            {
                var doc = XDocument.Parse(xml);
                foreach (var name in names)
                {
                    var el = Descendant(doc.Root, name);
                    if (el != null && !string.IsNullOrWhiteSpace(el.Value))
                        return el.Value;
                }
            }
            catch
            {
                // 非 XML 内容直接忽略。
            }
            return string.Empty;
        }

        private static long Long(string value, long defaultValue = 0)
            => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : defaultValue;

        private static long? NullableLong(string value)
            => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : null;

        private static double Double(string value)
            => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : 0;
    }
}
