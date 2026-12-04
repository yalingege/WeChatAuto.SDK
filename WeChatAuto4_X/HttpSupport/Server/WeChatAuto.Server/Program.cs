using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using OneOf;
using SqlSugar;
using WeChatAuto.Components;
using WeChatAuto.Models;
using WeChatAuto.Services;
using WeChatAuto.Utils;

var provider = WeAutomation.Initialize(config =>
{
    config.UseDatabaseRead = EnvBool("WECHATAUTO_USE_DATABASE_READ", true);
    config.DbTppe = Enum.TryParse<DbType>(Environment.GetEnvironmentVariable("WECHATAUTO_DB_TYPE"), true, out var dbType)
        ? dbType
        : DbType.Sqlite;
    config.ConnectionString = Env("WECHATAUTO_CONNECTION_STRING", "Data Source=wechat.db");
    config.WeChatStorageRoot = Env("WECHATAUTO_STORAGE_ROOT", config.WeChatStorageRoot);
    config.DatabaseKey = Env("WECHATAUTO_DATABASE_KEY", config.DatabaseKey);
    config.AutoExtractDatabaseKey = EnvBool("WECHATAUTO_AUTO_EXTRACT_DATABASE_KEY", config.AutoExtractDatabaseKey);
    config.DbStorage = Env("WECHATAUTO_DB_STORAGE", config.DbStorage);
    config.FirstRunDays = EnvInt("WECHATAUTO_FIRST_RUN_DAYS", config.FirstRunDays);
    config.SnsFirstRunDays = EnvInt("WECHATAUTO_SNS_FIRST_RUN_DAYS", config.SnsFirstRunDays);
    config.HotSyncIntervalSeconds = EnvDouble("WECHATAUTO_HOTSYNC_INTERVAL_SECONDS", config.HotSyncIntervalSeconds);
    config.HotSyncFirstRunTextOnly = EnvBool("WECHATAUTO_FIRST_RUN_TEXT_ONLY", config.HotSyncFirstRunTextOnly);
    config.HotSyncCopyLog = EnvBool("WECHATAUTO_HOTSYNC_COPY_LOG", config.HotSyncCopyLog);
});

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(new SdkServices(provider));
builder.Services.AddSingleton<WeChatRuntime>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    // 文档约定：请求/响应字段统一 snake_case。
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
});

var app = builder.Build();

var apiKey = Env("WECHATAUTO_API_KEY", null);
if (!string.IsNullOrWhiteSpace(apiKey))
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api") &&
            context.Request.Headers["X-API-Key"].ToString() != apiKey)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("Invalid or missing X-API-Key.");
            return;
        }
        await next();
    });
}

app.MapGet("/api/v1/clients", (WeChatRuntime runtime) =>
{
    try
    {
        return Results.Ok(runtime.GetAllClientsSafe().Select(ClientSummary));
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message);
    }
});

app.MapGet("/api/v1/clients/debug", (WeChatRuntime runtime) => Results.Ok(new
{
    clientCount = runtime.GetAllClientsSafe().Count,
    error = runtime.LastClientError
}));

app.MapPost("/api/v1/keys/scan", (WeChatRuntime runtime) =>
{
    try
    {
        WeChatKeyExtractor.ResetCache();
        var entries = WeChatKeyExtractor.ScanAndCache(WeAutomation.Config);
        return Results.Ok(new
        {
            accounts = entries.Count,
            dbKeys = entries.Sum(e => e.DbKeys?.Count ?? 0),
            wxids = entries.Select(e => e.OwnerWxId).ToArray(),
            log = WeChatKeyExtractor.GetLastLog()
        });
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message);
    }
});

app.MapGet("/api/v1/clients/{clientId}", (string clientId, WeChatRuntime runtime)
    => WithClient(runtime, clientId, c => Results.Ok(ClientSummary(c))));

app.MapGet("/api/v1/clients/{clientId}/owner-info", (string clientId, WeChatRuntime runtime)
    => WithClient(runtime, clientId, c => Results.Ok(new
    {
        nickName = c.NickName,
        wxid = c.Alias,
        userName = c.UserName,
        avatarPath = c.AvatorPath
    })));

app.MapGet("/api/v1/clients/{clientId}/version", (string clientId, WeChatRuntime runtime)
    => WithClient(runtime, clientId, c => Results.Ok(new { version = c.GetWechatVersion() })));

app.MapGet("/api/v1/clients/{clientId}/storage-root", async (string clientId, WeChatRuntime runtime)
    => await WithClientAsync(runtime, clientId, async c => Results.Ok(new
    {
        storageRoot = await c.GetWeChatStorageRootByAutomation()
    })));

app.MapPost("/api/v1/clients/{clientId}/messages/send", async (string clientId, SendMessageRequest request, WeChatRuntime runtime)
    => await WithClientAsync(runtime, clientId, async c =>
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Message))
            return Results.BadRequest(new { message = "message 不能为空" });
        await c.SendMessage(request.Who, request.Message, BuildAtUsers(request.AtUsers));
        return Results.Ok(new { sent = true, who = request.Who, message = request.Message });
    }));

app.MapPost("/api/v1/clients/{clientId}/messages/send-and-close", async (string clientId, SendMessageRequest request, WeChatRuntime runtime)
    => await WithClientAsync(runtime, clientId, async c =>
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Message))
            return Results.BadRequest(new { message = "message 不能为空" });
        await c.SendMessageAndClose(request.Who, request.Message, BuildAtUsers(request.AtUsers));
        return Results.Ok(new { sent = true, closed = true, who = request.Who, message = request.Message });
    }));

app.MapPost("/api/v1/clients/{clientId}/messages/send-file", async (string clientId, SendFileRequest request, WeChatRuntime runtime)
    => await WithClientAsync(runtime, clientId, async c =>
    {
        if (request == null || request.Files == null || request.Files.Count == 0)
            return Results.BadRequest(new { message = "files 不能为空" });
        await c.SendFile(request.Who, request.Files.ToArray());
        return Results.Ok(new { sent = true, who = request.Who, files = request.Files });
    }));

app.MapPost("/api/v1/clients/{clientId}/messages/send-file-and-close", async (string clientId, SendFileRequest request, WeChatRuntime runtime)
    => await WithClientAsync(runtime, clientId, async c =>
    {
        if (request == null || request.Files == null || request.Files.Count == 0)
            return Results.BadRequest(new { message = "files 不能为空" });
        await c.SendFileAndClose(request.Who, request.Files.ToArray());
        return Results.Ok(new { sent = true, closed = true, who = request.Who, files = request.Files });
    }));

app.MapPost("/api/v1/clients/{clientId}/messages/send-emoji", async (string clientId, SendEmojiRequest request, WeChatRuntime runtime)
    => await WithClientAsync(runtime, clientId, async c =>
    {
        if (request == null)
            return Results.BadRequest(new { message = "请求体不能为空" });

        OneOf<int, string> emoji;
        if (request.Index.HasValue)
            emoji = request.Index.Value;
        else if (!string.IsNullOrWhiteSpace(request.Emoji))
            emoji = request.Emoji;
        else
            return Results.BadRequest(new { message = "emoji 或 index 至少填一个" });

        await c.SendEmoji(request.Who, emoji, request.AtUsers);
        return Results.Ok(new { sent = true, who = request.Who });
    }));

app.MapGet("/api/v1/clients/{clientId}/database/contacts", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetAllContacts())));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/{userName}", (string clientId, string userName, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetContact(userName))));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/search", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.FindContacts(Q(ctx, "keyword", "q")))));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/by-wxid", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetContactsByWxId(Q(ctx, "wxid", "userName")))));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/by-nickname", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetContactsByNickName(Q(ctx, "nickName")))));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/by-remark", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetContactsByRemark(Q(ctx, "remark")))));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/by-show-name", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetContactsWithShowName(Q(ctx, "showName", "name")))));

app.MapGet("/api/v1/clients/{clientId}/database/contacts/by-show-name/first", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetContactWithShowName(Q(ctx, "showName", "name")))));

app.MapGet("/api/v1/clients/{clientId}/database/messages", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetChatMessages(
        Q(ctx, "chatUsername", "chat_username", "who"),
        QInt(ctx, 100, "take", "limit"),
        QLong(ctx, 0, "beforeSortSeq", "before_sort_seq")))));

app.MapGet("/api/v1/clients/{clientId}/database/messages/recent", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db =>
    {
        var chat = Q(ctx, "chatUsername", "chat_username", "who");
        var take = QInt(ctx, 100, "take", "limit");
        return Results.Ok(string.IsNullOrWhiteSpace(chat) ? db.GetRecentChatMessages(take) : db.GetRecentChatMessages(chat, take));
    }));

app.MapGet("/api/v1/clients/{clientId}/database/messages/new", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetNewMessages(
        QLong(ctx, 0, "afterSortSeq", "after_sort_seq", "cursor"),
        QInt(ctx, 1000, "take", "limit")))));

app.MapGet("/api/v1/clients/{clientId}/database/messages/by-time", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db =>
    {
        var from = QLong(ctx, 0, "from", "fromUnixSeconds");
        var to = QLong(ctx, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "to", "toUnixSeconds");
        return Results.Ok(db.GetMessagesByTime(from, to, QInt(ctx, 1000, "take", "limit")));
    }));

app.MapGet("/api/v1/clients/{clientId}/database/messages/since", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetMessagesSince(
        QLong(ctx, 0, "since", "sinceUnixSeconds"),
        QInt(ctx, 1000, "take", "limit")))));

app.MapGet("/api/v1/clients/{clientId}/database/messages/max-sort-seq", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(new { maxSortSeq = db.GetMaxSortSeq() })));

app.MapGet("/api/v1/clients/{clientId}/database/messages/search", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db =>
    {
        var keyword = Q(ctx, "keyword", "q");
        var chat = Q(ctx, "chatUsername", "chat_username", "who");
        var take = QInt(ctx, 100, "take", "limit");
        return Results.Ok(string.IsNullOrWhiteSpace(chat)
            ? db.SearchMessages(keyword, take)
            : db.SearchMessages(keyword, chat, take));
    }));

app.MapGet("/api/v1/clients/{clientId}/database/messages/search-all", (HttpContext ctx, WeChatRuntime runtime)
    => Results.Ok(runtime.Factory.SearchAllMessages(Q(ctx, "keyword", "q"), QInt(ctx, 100, "take", "limit"))));

app.MapGet("/api/v1/clients/{clientId}/database/rooms", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetChatRooms(
        Q(ctx, "keyword", "name"),
        QNullableInt(ctx, "localType", "local_type")))));

app.MapGet("/api/v1/clients/{clientId}/database/rooms/by-local-type", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetChatRoomsByLocalType(QInt(ctx, 0, "localType", "local_type")))));

app.MapGet("/api/v1/clients/{clientId}/database/rooms/{roomUsername}/members", (string clientId, string roomUsername, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetRoomMembers(roomUsername))));

app.MapGet("/api/v1/clients/{clientId}/database/rooms/by-show-name", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetAllChatRooms()
        .Where(r => string.Equals(r.ShowName, Q(ctx, "showName", "name"), StringComparison.Ordinal))
        .ToList())));

app.MapGet("/api/v1/clients/{clientId}/database/rooms/by-show-name/first", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetChatRoomWithShowName(Q(ctx, "showName", "name")))));

app.MapGet("/api/v1/clients/{clientId}/database/sns/posts", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db =>
    {
        var take = QInt(ctx, 100, "take", "limit");
        return Results.Ok(QBool(ctx, false, "refreshSNS", "refresh_sns")
            ? db.GetSnsPosts(take, true)
            : db.GetSnsPosts(take));
    }));

app.MapGet("/api/v1/clients/{clientId}/database/sns/posts/{tid:long}", (string clientId, long tid, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetSnsPost(tid))));

app.MapGet("/api/v1/clients/{clientId}/database/sns/posts/by-date", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db =>
    {
        var from = QLong(ctx, 0, "from", "fromUnixSeconds");
        if (from > 0)
            return Results.Ok(db.GetSnsPostsByDate(from, QLong(ctx, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "to", "toUnixSeconds")));
        return Results.Ok(db.GetSnsPostsByDate(QDate(ctx, DateTime.Today, "date")));
    }));

app.MapGet("/api/v1/clients/{clientId}/database/sns/posts/by-user", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetSnsPostsByUserName(Q(ctx, "userName", "username", "wxid")))));

app.MapGet("/api/v1/clients/{clientId}/database/sns/posts/by-show-name", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => Results.Ok(db.GetSnsPostsByShowName(Q(ctx, "showName", "name")))));

app.MapMethods("/api/v1/clients/{clientId}/database/query", new[] { "GET", "POST" },
    async (string clientId, HttpContext ctx, WeChatRuntime runtime, CancellationToken ct) =>
    {
        var sql = Q(ctx, "sql");
        if (string.IsNullOrWhiteSpace(sql) && ctx.Request.Method == "POST")
        {
            var body = await ctx.Request.ReadFromJsonAsync<SqlRequest>(ct);
            sql = body?.Sql;
        }
        var finalSql = sql;
        return WithDb(runtime, clientId, db => Results.Ok(db.Query(finalSql)));
    });

app.MapGet("/api/v1/clients/{clientId}/database/direct/tables", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithClient(runtime, clientId, c =>
    {
        if (c.DirectDatabase == null)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        return Results.Ok(c.DirectDatabase.GetTableNames(Q(ctx, "database", "db") ?? "contact"));
    }));

app.MapGet("/api/v1/clients/{clientId}/database/direct/files", (string clientId, WeChatRuntime runtime)
    => WithClient(runtime, clientId, c => c.DirectDatabase == null
        ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
        : Results.Ok(c.DirectDatabase.GetDatabaseFiles())));

app.MapMethods("/api/v1/clients/{clientId}/database/direct/query", new[] { "GET", "POST" },
    async (string clientId, HttpContext ctx, WeChatRuntime runtime, CancellationToken ct) =>
    {
        var sql = Q(ctx, "sql");
        var database = Q(ctx, "database", "db");
        if (ctx.Request.Method == "POST")
        {
            var body = await ctx.Request.ReadFromJsonAsync<DirectSqlRequest>(ct);
            if (string.IsNullOrWhiteSpace(sql)) sql = body?.Sql;
            if (string.IsNullOrWhiteSpace(database)) database = body?.Database;
        }
        var finalSql = sql;
        var finalDatabase = string.IsNullOrWhiteSpace(database) ? "contact" : database;
        return WithClient(runtime, clientId, c =>
        {
            if (c.DirectDatabase == null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            try
            {
                return Results.Ok(c.DirectDatabase.Query(finalDatabase, finalSql));
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.Message);
            }
        });
    });

app.MapGet("/api/v1/stream/messages", async (HttpContext ctx, WeChatRuntime runtime, CancellationToken ct) =>
{
    ctx.Response.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    var mode = (Q(ctx, "whitelist") ?? "auto").ToLowerInvariant();
    if (mode != "true" && mode != "false")
        mode = "auto";

    var peers = (Q(ctx, "peers") ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    var policy = new MessageStreamPolicy(runtime, mode, peers);
    await policy.RefreshAsync();

    var reader = DatabaseReadStream.Subscribe(ct);
    await WriteSse(ctx, "hello", new
    {
        serverTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        accounts = runtime.GetMaxSortSeqByAccountSafe(),
        policy = policy.Snapshot()
    }, ct);

    var waitTask = reader.WaitToReadAsync(ct).AsTask();
    var nextPolicyCheck = DateTime.UtcNow.AddSeconds(5);
    var nextPing = DateTime.UtcNow.AddSeconds(15);

    try
    {
        while (!ct.IsCancellationRequested)
        {
            var finished = await Task.WhenAny(waitTask, Task.Delay(500, ct));
            if (finished == waitTask)
            {
                if (!await waitTask)
                    break;

                while (reader.TryRead(out var message))
                {
                    if (!policy.IsAllowed(message))
                        continue;
                    await WriteSse(ctx, "messages", new
                    {
                        messages = new[] { message },
                        fromWechatWxId = message.FromWechatWxId,
                        maxSortSeq = runtime.GetMaxSortSeqByAccountSafe()
                    }, ct);
                }
                waitTask = reader.WaitToReadAsync(ct).AsTask();
            }

            if (DateTime.UtcNow >= nextPolicyCheck)
            {
                nextPolicyCheck = DateTime.UtcNow.AddSeconds(5);
                if (await policy.RefreshAsync())
                    await WriteSse(ctx, "policy", policy.Snapshot(), ct);
            }

            if (DateTime.UtcNow >= nextPing)
            {
                nextPing = DateTime.UtcNow.AddSeconds(15);
                await WriteSse(ctx, "ping", new { time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, ct);
            }
        }
    }
    catch (OperationCanceledException)
    {
        // 客户端断开，正常退出。
    }
    catch (Exception ex)
    {
        await WriteSse(ctx, "error", new { message = ex.Message }, CancellationToken.None);
    }
});

app.MapGet("/api/v1/routes", () => Results.Ok(new
{
    naming = "snake_case",
    routes = new[]
    {
        new { method = "GET", path = "/api/v1/clients", description = "客户端列表" },
        new { method = "GET", path = "/api/v1/clients/{clientId}", description = "单个客户端" },
        new { method = "POST", path = "/api/v1/clients/{clientId}/messages/send", description = "发送文本消息" },
        new { method = "GET", path = "/api/v1/clients/{clientId}/database/contacts", description = "联系人" },
        new { method = "GET", path = "/api/v1/clients/{clientId}/database/rooms", description = "群列表" },
        new { method = "GET", path = "/api/v1/clients/{clientId}/database/messages", description = "会话历史" },
        new { method = "GET", path = "/api/v1/clients/{clientId}/database/messages/recent", description = "最近消息" },
        new { method = "GET", path = "/api/v1/clients/{clientId}/database/messages/new", description = "增量消息" },
        new { method = "GET", path = "/api/v1/stream/messages", description = "SSE 消息推送" },
        new { method = "GET", path = "/api/v1/contacts", description = "兼容旧路由" },
        new { method = "GET", path = "/api/v1/friends", description = "兼容旧路由" },
        new { method = "GET", path = "/api/v1/groups", description = "兼容旧路由" },
        new { method = "GET", path = "/api/v1/conversations", description = "兼容旧路由" },
        new { method = "GET", path = "/api/v1/conversations/visible-titles", description = "兼容旧路由" },
        new { method = "GET", path = "/api/v1/messages/history", description = "兼容旧路由" },
        new { method = "GET", path = "/swagger", description = "接口文档 UI" },
        new { method = "GET", path = "/swagger/v1/swagger.json", description = "OpenAPI 3.0 文档" }
    }
}));

// ── 旧连接器兼容路由：同时支持 /api/v1/xxx 和 /api/v1/clients/{clientId}/xxx ──
app.MapGet("/api/v1/contacts", (HttpContext ctx, WeChatRuntime runtime)
    => WithLegacyDb(runtime, ctx, LegacyContacts));
app.MapGet("/api/v1/clients/{clientId}/contacts", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, LegacyContacts));

app.MapGet("/api/v1/friends", (HttpContext ctx, WeChatRuntime runtime)
    => WithLegacyDb(runtime, ctx, LegacyFriends));
app.MapGet("/api/v1/clients/{clientId}/friends", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, LegacyFriends));

app.MapGet("/api/v1/groups", (HttpContext ctx, WeChatRuntime runtime)
    => WithLegacyDb(runtime, ctx, LegacyGroups));
app.MapGet("/api/v1/clients/{clientId}/groups", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, LegacyGroups));

app.MapGet("/api/v1/conversations", (HttpContext ctx, WeChatRuntime runtime)
    => WithLegacyDb(runtime, ctx, LegacyConversations));
app.MapGet("/api/v1/clients/{clientId}/conversations", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, LegacyConversations));

app.MapGet("/api/v1/conversations/visible-titles", (HttpContext ctx, WeChatRuntime runtime)
    => WithLegacyDb(runtime, ctx, LegacyVisibleTitles));
app.MapGet("/api/v1/clients/{clientId}/conversations/visible-titles", (string clientId, WeChatRuntime runtime)
    => WithDb(runtime, clientId, LegacyVisibleTitles));

app.MapGet("/api/v1/messages/history", (HttpContext ctx, WeChatRuntime runtime)
    => WithLegacyDb(runtime, ctx, db => LegacyMessagesHistory(db, ctx)));
app.MapGet("/api/v1/clients/{clientId}/messages/history", (string clientId, HttpContext ctx, WeChatRuntime runtime)
    => WithDb(runtime, clientId, db => LegacyMessagesHistory(db, ctx)));

// 接口文档：/swagger（自带调试页面）、/swagger/v1/swagger.json（标准 OpenAPI 3.0）。
SwaggerEndpoints.Map(app);

app.Run();

static Dictionary<string, object> ClientSummary(WeChatClient c) => new()
{
    // 显式键名：匿名类型（或类）里 wxid / wxId 仅大小写不同，会被 JsonTypeInfo
    // 判定为绑定同一个构造参数而在写响应时抛 InvalidOperationException。
    // 字典键不受 PropertyNamingPolicy 影响，这里直接写最终 snake_case 名称。
    // 额外保留 wxid，兼容旧连接器。
    ["client_id"] = c.UserName,
    ["nick_name"] = c.NickName,
    ["wxid"] = c.Alias,
    ["wx_id"] = c.Alias,
    ["avatar_path"] = c.AvatorPath,
    ["process_id"] = c.WeChatProcessID,
    ["taskbar_index"] = c.WechatIndex
};

static IResult WithClient(WeChatRuntime runtime, string clientId, Func<WeChatClient, IResult> action)
{
    var client = runtime.Resolve(clientId);
    if (client == null)
        return Results.NotFound(new { message = $"客户端[{clientId}]不存在" });
    try { return action(client); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
}

static async Task<IResult> WithClientAsync(WeChatRuntime runtime, string clientId, Func<WeChatClient, Task<IResult>> action)
{
    var client = runtime.Resolve(clientId);
    if (client == null)
        return Results.NotFound(new { message = $"客户端[{clientId}]不存在" });
    try { return await action(client); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
}

static IResult WithDb(WeChatRuntime runtime, string clientId, Func<DatabaseReadQuery, IResult> action)
    => WithClient(runtime, clientId, c =>
    {
        if (c.Database == null)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        try { return action(c.Database); }
        catch (Exception ex) { return Results.Problem(ex.Message); }
    });

static IResult WithLegacyDb(WeChatRuntime runtime, HttpContext ctx, Func<DatabaseReadQuery, IResult> action)
{
    var clientId = Q(ctx, "clientId", "client_id", "wxid", "wx_id");
    var client = string.IsNullOrWhiteSpace(clientId)
        ? runtime.GetAllClientsSafe().FirstOrDefault()
        : runtime.Resolve(clientId);
    if (client == null)
        return Results.NotFound(new { message = "没有在线微信客户端" });
    if (client.Database == null)
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    try { return action(client.Database); }
    catch (Exception ex) { return Results.Problem(ex.Message); }
}

static Dictionary<string, object> LegacyContact(WeChatContact c) => new()
{
    // 同 ClientSummary：userName/username、nickName/nickname 只有大小写差异，
    // 用匿名类型会在序列化阶段崩溃，这里改用字典并显式给出 snake_case 键。
    ["wxid"] = c.UserName,
    ["user_name"] = c.UserName,
    ["username"] = c.UserName,
    ["nick_name"] = c.NickName,
    ["nickname"] = c.NickName,
    ["remark"] = c.Remark,
    ["alias"] = c.Alias,
    ["show_name"] = c.ShowName,
    ["avatar"] = c.SmallHeadUrl,
    ["local_type"] = c.LocalType
};

static IResult LegacyContacts(DatabaseReadQuery db)
    => Results.Ok(db.GetAllContacts()
        .OrderBy(c => c.UserName)
        .Select(LegacyContact)
        .ToList());

static IResult LegacyFriends(DatabaseReadQuery db)
    => Results.Ok(db.GetAllContacts()
        .Where(c => c.LocalType == 1 &&
                    !(c.UserName ?? string.Empty).EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase))
        .OrderBy(c => c.UserName)
        .Select(LegacyContact)
        .ToList());

static IResult LegacyGroups(DatabaseReadQuery db)
    => Results.Ok(db.GetAllChatRooms()
        .OrderBy(c => c.UserName)
        .Select(LegacyContact)
        .ToList());

static IResult LegacyConversations(DatabaseReadQuery db)
{
    var contacts = db.GetAllContacts()
        .ToDictionary(c => c.UserName ?? string.Empty, StringComparer.OrdinalIgnoreCase);
    var rows = db.GetRecentChatMessages(5000)
        .Where(m => !string.IsNullOrWhiteSpace(m.ChatUsername))
        .GroupBy(m => m.ChatUsername, StringComparer.OrdinalIgnoreCase)
        .Select(g =>
        {
            var last = g.OrderByDescending(m => m.SortSeq).FirstOrDefault();
            contacts.TryGetValue(g.Key, out var contact);
            return new
            {
                chatUsername = g.Key,
                username = g.Key,
                title = contact?.ShowName ?? g.Key,
                nickName = contact?.NickName ?? string.Empty,
                remark = contact?.Remark ?? string.Empty,
                lastMessage = last?.Content ?? string.Empty,
                lastMessageType = last?.LocalType ?? 0,
                lastSortSeq = last?.SortSeq ?? 0,
                lastTime = last?.MsgCreateTime ?? 0
            };
        })
        .OrderByDescending(x => x.lastSortSeq)
        .ToList();
    return Results.Ok(rows);
}

static IResult LegacyVisibleTitles(DatabaseReadQuery db)
{
    var contacts = db.GetAllContacts()
        .ToDictionary(c => c.UserName ?? string.Empty, StringComparer.OrdinalIgnoreCase);
    var titles = db.GetRecentChatMessages(5000)
        .Select(m => m.ChatUsername)
        .Where(name => !string.IsNullOrWhiteSpace(name))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(name => contacts.TryGetValue(name, out var contact) ? contact.ShowName : name)
        .ToList();
    return Results.Ok(titles);
}

static IResult LegacyMessagesHistory(DatabaseReadQuery db, HttpContext ctx)
{
    var chat = Q(ctx, "who", "chatUsername", "chat_username", "chat_user_name", "username");
    var take = QInt(ctx, 100, "take", "limit");
    var before = QLong(ctx, 0, "beforeSortSeq", "before_sort_seq", "before");
    var rows = string.IsNullOrWhiteSpace(chat)
        ? db.GetRecentChatMessages(take)
        : db.GetChatMessages(chat, take, before);
    return Results.Ok(rows);
}

static async Task WriteSse(HttpContext ctx, string eventName, object data, CancellationToken ct)
{
    var json = JsonSerializer.Serialize(data, SseJson.Options);
    await ctx.Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
    await ctx.Response.Body.FlushAsync(ct);
}

static string Q(HttpContext ctx, params string[] names)
{
    foreach (var name in names)
        if (ctx.Request.Query.TryGetValue(name, out var value))
            return value.ToString();
    return null;
}

static int QInt(HttpContext ctx, int defaultValue, params string[] names)
    => int.TryParse(Q(ctx, names), out var value) ? value : defaultValue;

static long QLong(HttpContext ctx, long defaultValue, params string[] names)
    => long.TryParse(Q(ctx, names), out var value) ? value : defaultValue;

static int? QNullableInt(HttpContext ctx, params string[] names)
    => int.TryParse(Q(ctx, names), out var value) ? value : null;

static bool QBool(HttpContext ctx, bool defaultValue, params string[] names)
    => bool.TryParse(Q(ctx, names), out var value) ? value : defaultValue;

static DateTime QDate(HttpContext ctx, DateTime defaultValue, params string[] names)
    => DateTime.TryParse(Q(ctx, names), out var value) ? value : defaultValue;

static string Env(string name, string defaultValue)
{
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
}

static bool EnvBool(string name, bool defaultValue)
    => bool.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : defaultValue;

static int EnvInt(string name, int defaultValue)
    => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : defaultValue;

static double EnvDouble(string name, double defaultValue)
    => double.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : defaultValue;

static OneOf<string, string[], List<string>> BuildAtUsers(List<string> users)
{
    OneOf<string, string[], List<string>> result = default;
    if (users != null && users.Count > 0)
        result = users.ToArray();
    return result;
}

sealed class SendMessageRequest
{
    public string Who { get; set; }
    public string Message { get; set; }

    [JsonPropertyName("at_users")]
    public List<string> AtUsers { get; set; }

    [JsonPropertyName("atUsers")]
    public List<string> AtUsersCamel
    {
        get => AtUsers;
        set => AtUsers = value;
    }
}

sealed class SendFileRequest
{
    public string Who { get; set; }
    public List<string> Files { get; set; }
}

sealed class SendEmojiRequest
{
    public string Who { get; set; }
    public string Emoji { get; set; }
    public int? Index { get; set; }

    [JsonPropertyName("at_users")]
    public List<string> AtUsers { get; set; }

    [JsonPropertyName("atUsers")]
    public List<string> AtUsersCamel
    {
        get => AtUsers;
        set => AtUsers = value;
    }
}

sealed class SqlRequest
{
    public string Sql { get; set; }
}

sealed class DirectSqlRequest
{
    public string Sql { get; set; }
    public string Database { get; set; }
}

sealed class SdkServices
{
    public SdkServices(IServiceProvider provider)
    {
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public IServiceProvider Provider { get; }
}

sealed class WeChatRuntime
{
    private readonly SdkServices _sdk;
    private readonly Lazy<WeChatClientFactory> _factory;

    public WeChatRuntime(SdkServices sdk)
    {
        _sdk = sdk ?? throw new ArgumentNullException(nameof(sdk));
        _factory = new Lazy<WeChatClientFactory>(() => _sdk.Provider.GetRequiredService<WeChatClientFactory>(),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public WeChatClientFactory Factory => _factory.Value;

    public string LastClientError { get; private set; }

    public WeChatClient Resolve(string clientId)
    {
        try { return Factory.ResolveClient(clientId); }
        catch (Exception ex) { LastClientError = ex.ToString(); return null; }
    }

    public IReadOnlyList<WeChatClient> GetAllClientsSafe()
    {
        try
        {
            var clients = Factory.GetWeChatClientList().Values.ToList();
            if (clients.Count > 0)
                LastClientError = null;
            return clients;
        }
        catch (Exception ex)
        {
            LastClientError = ex.ToString();
            return Array.Empty<WeChatClient>();
        }
    }

    public Dictionary<string, long> GetMaxSortSeqByAccountSafe()
    {
        try { return Factory.GetMaxSortSeqByAccount(); }
        catch { return new Dictionary<string, long>(); }
    }
}

sealed class MessageStreamPolicy
{
    private readonly WeChatRuntime _runtime;
    private readonly string _mode;
    private HashSet<string> _business = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public MessageStreamPolicy(WeChatRuntime runtime, string mode, HashSet<string> peers)
    {
        _runtime = runtime;
        _mode = mode;
        Peers = peers ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public HashSet<string> Peers { get; }

    public async Task<bool> RefreshAsync()
    {
        if (_mode == "false")
            return false;

        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var client = _runtime.GetAllClientsSafe().FirstOrDefault(c => c.Database != null);
            if (client != null)
            {
                var rows = client.Database.Query(
                    "SELECT ChatUsername FROM client_sessions WHERE Tag = 'reply'");
                foreach (var row in rows)
                    if (row.TryGetValue("ChatUsername", out var value) && value != null)
                        next.Add(value.ToString());
            }
        }
        catch
        {
            // 没有 client_sessions 表时按“不过滤”处理。
        }

        if (next.SetEquals(_business))
            return false;
        _business = next;
        return true;
    }

    public bool IsAllowed(WeChatMessage message)
    {
        if (_mode == "false")
            return true;
        if (Peers.Contains(message?.ChatUsername))
            return true;
        if (_mode == "auto" && _business.Count == 0)
            return true;
        return _business.Contains(message?.ChatUsername ?? string.Empty);
    }

    public object Snapshot() => new
    {
        mode = _mode,
        peers = Peers.ToArray(),
        business = _business.ToArray()
    };
}

static class SseJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
}
