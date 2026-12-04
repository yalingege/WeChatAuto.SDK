using System.Text.Encodings.Web;
using System.Text.Json;

/// <summary>
/// 零依赖的 OpenAPI 3.0 文档与在线调试页面。
/// 说明：本项目未引入 Swashbuckle / Microsoft.AspNetCore.OpenApi 包（环境无 NuGet），
/// 因此手工输出 /swagger/v1/swagger.json，并用自带的离线页面渲染（不依赖 CDN）。
/// </summary>
internal static class SwaggerEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/", () => Results.Redirect("/swagger"));
        app.MapGet("/swagger", () => Results.Content(UiHtml, "text/html; charset=utf-8"));
        app.MapGet("/swagger/index.html", () => Results.Content(UiHtml, "text/html; charset=utf-8"));
        app.MapGet("/swagger/v1/swagger.json", () => Results.Text(BuildSpec(), "application/json; charset=utf-8"));
    }

    #region OpenAPI 文档

    private static readonly JsonSerializerOptions SpecJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string BuildSpec()
    {
        var paths = new Dictionary<string, object>
        {
            // ── 客户端 ──
            ["/api/v1/clients"] = Methods(
                ("get", Op("客户端", "获取全部微信客户端概要列表",
                    description: "首次调用会初始化微信客户端，可能需要数秒。字段：client_id / nick_name / wxid / wx_id / avatar_path / process_id / taskbar_index。"))),

            ["/api/v1/clients/debug"] = Methods(
                ("get", Op("客户端", "客户端诊断信息", description: "返回客户端数量与最近一次获取失败的错误详情。"))),

            ["/api/v1/clients/{clientId}"] = Methods(
                ("get", Op("客户端", "获取单个客户端概要", new object[] { Cid() }))),

            ["/api/v1/clients/{clientId}/owner-info"] = Methods(
                ("get", Op("客户端", "获取本微信个人信息", new object[] { Cid() },
                    description: "返回 nick_name / wxid / user_name / avatar_path。"))),

            ["/api/v1/clients/{clientId}/version"] = Methods(
                ("get", Op("客户端", "获取微信版本号", new object[] { Cid() }))),

            ["/api/v1/clients/{clientId}/storage-root"] = Methods(
                ("get", Op("客户端", "通过界面读取微信存储位置", new object[] { Cid() }))),

            ["/api/v1/keys/scan"] = Methods(
                ("post", Op("客户端", "重新扫描并缓存数据库密钥",
                    description: "扫描微信进程内存提取各账号的数据库密钥，结果写入本地缓存。"))),

            // ── 消息发送 ──
            ["/api/v1/clients/{clientId}/messages/send"] = Methods(
                ("post", Op("消息发送", "发送文本消息", new object[] { Cid() },
                    Body(("who", "string", true, "好友 / 群昵称"),
                         ("message", "string", true, "文本内容"),
                         ("at_users", "array", false, "要 @ 的成员昵称列表"))))),

            ["/api/v1/clients/{clientId}/messages/send-and-close"] = Methods(
                ("post", Op("消息发送", "发送文本消息并关闭会话", new object[] { Cid() },
                    Body(("who", "string", true, "好友 / 群昵称"),
                         ("message", "string", true, "文本内容"),
                         ("at_users", "array", false, "要 @ 的成员昵称列表"))))),

            ["/api/v1/clients/{clientId}/messages/send-file"] = Methods(
                ("post", Op("消息发送", "发送文件", new object[] { Cid() },
                    Body(("who", "string", true, "好友 / 群昵称"),
                         ("files", "array", true, "文件绝对路径列表"))))),

            ["/api/v1/clients/{clientId}/messages/send-file-and-close"] = Methods(
                ("post", Op("消息发送", "发送文件并关闭会话", new object[] { Cid() },
                    Body(("who", "string", true, "好友 / 群昵称"),
                         ("files", "array", true, "文件绝对路径列表"))))),

            ["/api/v1/clients/{clientId}/messages/send-emoji"] = Methods(
                ("post", Op("消息发送", "发送表情", new object[] { Cid() },
                    Body(("who", "string", true, "好友 / 群昵称"),
                         ("emoji", "string", false, "表情名称"),
                         ("index", "integer", false, "表情索引，与 emoji 二选一"),
                         ("at_users", "array", false, "要 @ 的成员昵称列表"))))),

            // ── 数据读取：联系人 ──
            ["/api/v1/clients/{clientId}/database/contacts"] = Methods(
                ("get", Op("数据读取", "全部联系人", new object[] { Cid() }))),

            ["/api/v1/clients/{clientId}/database/contacts/{userName}"] = Methods(
                ("get", Op("数据读取", "按 wxid 获取联系人", new object[] { Cid(), PathP("userName", "联系人 wxid") }))),

            ["/api/v1/clients/{clientId}/database/contacts/search"] = Methods(
                ("get", Op("数据读取", "搜索联系人", new object[] { Cid(), QueryP("keyword", "string", false, "关键词") }))),

            ["/api/v1/clients/{clientId}/database/contacts/by-wxid"] = Methods(
                ("get", Op("数据读取", "按 wxid 精确查询联系人", new object[] { Cid(), QueryP("wxid", "string", true, "联系人 wxid") }))),

            ["/api/v1/clients/{clientId}/database/contacts/by-nickname"] = Methods(
                ("get", Op("数据读取", "按昵称查询联系人", new object[] { Cid(), QueryP("nickName", "string", true, "昵称") }))),

            ["/api/v1/clients/{clientId}/database/contacts/by-remark"] = Methods(
                ("get", Op("数据读取", "按备注查询联系人", new object[] { Cid(), QueryP("remark", "string", true, "备注") }))),

            ["/api/v1/clients/{clientId}/database/contacts/by-show-name"] = Methods(
                ("get", Op("数据读取", "按显示名查询联系人", new object[] { Cid(), QueryP("showName", "string", true, "显示名") }))),

            ["/api/v1/clients/{clientId}/database/contacts/by-show-name/first"] = Methods(
                ("get", Op("数据读取", "按显示名查询第一个联系人", new object[] { Cid(), QueryP("showName", "string", true, "显示名") }))),

            // ── 数据读取：消息 ──
            ["/api/v1/clients/{clientId}/database/messages"] = Methods(
                ("get", Op("数据读取", "会话历史消息", new object[]
                {
                    Cid(),
                    QueryP("chatUsername", "string", true, "会话 wxid"),
                    QueryP("take", "integer", false, "条数，默认 100"),
                    QueryP("beforeSortSeq", "integer", false, "游标：只取该 sort_seq 之前的数据")
                }))),

            ["/api/v1/clients/{clientId}/database/messages/recent"] = Methods(
                ("get", Op("数据读取", "最近消息（可跨会话）", new object[]
                {
                    Cid(),
                    QueryP("chatUsername", "string", false, "会话 wxid，留空则取全部会话"),
                    QueryP("take", "integer", false, "条数，默认 100")
                }))),

            ["/api/v1/clients/{clientId}/database/messages/new"] = Methods(
                ("get", Op("数据读取", "增量消息", new object[]
                {
                    Cid(),
                    QueryP("afterSortSeq", "integer", false, "游标：只取该 sort_seq 之后的数据"),
                    QueryP("take", "integer", false, "条数，默认 1000")
                }))),

            ["/api/v1/clients/{clientId}/database/messages/by-time"] = Methods(
                ("get", Op("数据读取", "按时间范围查询消息", new object[]
                {
                    Cid(),
                    QueryP("from", "integer", false, "起始 Unix 秒"),
                    QueryP("to", "integer", false, "结束 Unix 秒，默认当前时间"),
                    QueryP("take", "integer", false, "条数，默认 1000")
                }))),

            ["/api/v1/clients/{clientId}/database/messages/since"] = Methods(
                ("get", Op("数据读取", "查询某时间点之后的消息", new object[]
                {
                    Cid(),
                    QueryP("since", "integer", false, "起始 Unix 秒"),
                    QueryP("take", "integer", false, "条数，默认 1000")
                }))),

            ["/api/v1/clients/{clientId}/database/messages/max-sort-seq"] = Methods(
                ("get", Op("数据读取", "获取当前最大 sort_seq", new object[] { Cid() }))),

            ["/api/v1/clients/{clientId}/database/messages/search"] = Methods(
                ("get", Op("数据读取", "搜索消息", new object[]
                {
                    Cid(),
                    QueryP("keyword", "string", true, "关键词"),
                    QueryP("chatUsername", "string", false, "限定会话 wxid"),
                    QueryP("take", "integer", false, "条数，默认 100")
                }))),

            ["/api/v1/clients/{clientId}/database/messages/search-all"] = Methods(
                ("get", Op("数据读取", "跨账号搜索消息", new object[]
                {
                    Cid(),
                    QueryP("keyword", "string", true, "关键词"),
                    QueryP("take", "integer", false, "条数，默认 100")
                }))),

            // ── 数据读取：群 ──
            ["/api/v1/clients/{clientId}/database/rooms"] = Methods(
                ("get", Op("数据读取", "群列表", new object[]
                {
                    Cid(),
                    QueryP("keyword", "string", false, "群名关键词"),
                    QueryP("localType", "integer", false, "群类型过滤")
                }))),

            ["/api/v1/clients/{clientId}/database/rooms/by-local-type"] = Methods(
                ("get", Op("数据读取", "按群类型查询群", new object[] { Cid(), QueryP("localType", "integer", true, "群类型") }))),

            ["/api/v1/clients/{clientId}/database/rooms/{roomUsername}/members"] = Methods(
                ("get", Op("数据读取", "群成员列表", new object[] { Cid(), PathP("roomUsername", "群 wxid（xxx@chatroom）") }))),

            ["/api/v1/clients/{clientId}/database/rooms/by-show-name"] = Methods(
                ("get", Op("数据读取", "按群显示名查询群", new object[] { Cid(), QueryP("showName", "string", true, "群显示名") }))),

            ["/api/v1/clients/{clientId}/database/rooms/by-show-name/first"] = Methods(
                ("get", Op("数据读取", "按群显示名查询第一个群", new object[] { Cid(), QueryP("showName", "string", true, "群显示名") }))),

            // ── 数据读取：朋友圈 ──
            ["/api/v1/clients/{clientId}/database/sns/posts"] = Methods(
                ("get", Op("朋友圈", "朋友圈列表", new object[]
                {
                    Cid(),
                    QueryP("take", "integer", false, "条数，默认 100"),
                    QueryP("refreshSNS", "boolean", false, "是否强制刷新")
                }))),

            ["/api/v1/clients/{clientId}/database/sns/posts/{tid}"] = Methods(
                ("get", Op("朋友圈", "单条朋友圈", new object[] { Cid(), PathP("tid", "朋友圈 tid") }))),

            ["/api/v1/clients/{clientId}/database/sns/posts/by-date"] = Methods(
                ("get", Op("朋友圈", "按日期查询朋友圈", new object[]
                {
                    Cid(),
                    QueryP("from", "integer", false, "起始 Unix 秒"),
                    QueryP("to", "integer", false, "结束 Unix 秒"),
                    QueryP("date", "string", false, "日期，如 2026-12-04")
                }))),

            ["/api/v1/clients/{clientId}/database/sns/posts/by-user"] = Methods(
                ("get", Op("朋友圈", "按发布人查询朋友圈", new object[] { Cid(), QueryP("userName", "string", true, "发布人 wxid") }))),

            ["/api/v1/clients/{clientId}/database/sns/posts/by-show-name"] = Methods(
                ("get", Op("朋友圈", "按发布人显示名查询朋友圈", new object[] { Cid(), QueryP("showName", "string", true, "发布人显示名") }))),

            // ── 数据读取：SQL ──
            ["/api/v1/clients/{clientId}/database/query"] = Methods(
                ("get", Op("数据读取", "执行只读 SQL（GET）", new object[] { Cid(), QueryP("sql", "string", true, "SELECT 语句") })),
                ("post", Op("数据读取", "执行只读 SQL（POST）", new object[] { Cid() },
                    Body(("sql", "string", true, "SELECT 语句"))))),

            ["/api/v1/clients/{clientId}/database/direct/tables"] = Methods(
                ("get", Op("数据读取", "列出直连数据库的表", new object[]
                {
                    Cid(),
                    QueryP("database", "string", false, "库名，默认 contact")
                }))),

            ["/api/v1/clients/{clientId}/database/direct/files"] = Methods(
                ("get", Op("数据读取", "列出直连数据库文件", new object[] { Cid() }))),

            ["/api/v1/clients/{clientId}/database/direct/query"] = Methods(
                ("get", Op("数据读取", "直连数据库查询（GET）", new object[]
                {
                    Cid(),
                    QueryP("sql", "string", true, "SQL 语句"),
                    QueryP("database", "string", false, "库名，默认 contact")
                })),
                ("post", Op("数据读取", "直连数据库查询（POST）", new object[] { Cid() },
                    Body(("sql", "string", true, "SQL 语句"),
                         ("database", "string", false, "库名，默认 contact"))))),

            // ── 实时推送 ──
            ["/api/v1/stream/messages"] = Methods(
                ("get", Op("实时推送", "订阅增量消息（SSE）", new object[]
                {
                    QueryP("whitelist", "string", false, "true / false / auto，默认 auto"),
                    QueryP("peers", "string", false, "逗号分隔的白名单会话")
                },
                    sse: true,
                    description: "text/event-stream 长连接。事件：hello（连接建立）、messages（新消息）、policy（白名单变更）、ping（心跳）、error。"))),

            // ── 兼容旧接口 ──
            ["/api/v1/contacts"] = Methods(("get", Legacy("全部联系人（默认取第一个在线账号）"))),
            ["/api/v1/friends"] = Methods(("get", Legacy("好友列表（默认取第一个在线账号）"))),
            ["/api/v1/groups"] = Methods(("get", Legacy("群列表（默认取第一个在线账号）"))),
            ["/api/v1/conversations"] = Methods(("get", Legacy("会话列表（默认取第一个在线账号）"))),
            ["/api/v1/conversations/visible-titles"] = Methods(("get", Legacy("可见会话标题（默认取第一个在线账号）"))),
            ["/api/v1/messages/history"] = Methods(
                ("get", Op("兼容旧接口", "历史消息（默认取第一个在线账号）", new object[]
                {
                    QueryP("who", "string", false, "会话 wxid，留空取最近消息"),
                    QueryP("take", "integer", false, "条数，默认 100"),
                    QueryP("beforeSortSeq", "integer", false, "游标")
                }))),

            ["/api/v1/clients/{clientId}/contacts"] = Methods(("get", Legacy("全部联系人", true))),
            ["/api/v1/clients/{clientId}/friends"] = Methods(("get", Legacy("好友列表", true))),
            ["/api/v1/clients/{clientId}/groups"] = Methods(("get", Legacy("群列表", true))),
            ["/api/v1/clients/{clientId}/conversations"] = Methods(("get", Legacy("会话列表", true))),
            ["/api/v1/clients/{clientId}/conversations/visible-titles"] = Methods(("get", Legacy("可见会话标题", true))),
            ["/api/v1/clients/{clientId}/messages/history"] = Methods(
                ("get", Op("兼容旧接口", "历史消息", new object[]
                {
                    Cid(),
                    QueryP("who", "string", false, "会话 wxid"),
                    QueryP("take", "integer", false, "条数，默认 100"),
                    QueryP("beforeSortSeq", "integer", false, "游标")
                }))),

            // ── 系统 ──
            ["/api/v1/routes"] = Methods(("get", Op("系统", "路由清单", description: "返回命名策略与全部路由列表。"))),
            ["/swagger/v1/swagger.json"] = Methods(("get", Op("系统", "OpenAPI 3.0 文档", description: "可直接导入 Postman / Apifox / 代码生成器。")))
        };

        var doc = new Dictionary<string, object>
        {
            ["openapi"] = "3.0.3",
            ["info"] = new Dictionary<string, object>
            {
                ["title"] = "WeChatAuto HTTP API",
                ["version"] = "1.0.0",
                ["description"] =
                    "WeChatAuto SDK 的 HTTP 服务端。\n\n" +
                    "· 所有 JSON 字段统一 snake_case。\n" +
                    "· 若服务端设置了环境变量 WECHATAUTO_API_KEY，则所有 /api 请求必须携带请求头 X-API-Key。\n" +
                    "· clientId 支持昵称、wxid 或进程 ID。"
            },
            ["servers"] = new object[]
            {
                new Dictionary<string, object> { ["url"] = "/", ["description"] = "当前服务" }
            },
            ["tags"] = new object[]
            {
                Tag("客户端", "微信客户端发现与账号信息"),
                Tag("消息发送", "文本 / 文件 / 表情发送"),
                Tag("数据读取", "联系人、消息、群、SQL 查询"),
                Tag("朋友圈", "朋友圈数据读取"),
                Tag("实时推送", "SSE 增量消息流"),
                Tag("兼容旧接口", "旧版连接器使用的路由，字段同时保留新旧别名"),
                Tag("系统", "路由清单与接口文档")
            },
            ["components"] = new Dictionary<string, object>
            {
                ["securitySchemes"] = new Dictionary<string, object>
                {
                    ["ApiKey"] = new Dictionary<string, object>
                    {
                        ["type"] = "apiKey",
                        ["in"] = "header",
                        ["name"] = "X-API-Key",
                        ["description"] = "仅当服务端设置了 WECHATAUTO_API_KEY 时需要"
                    }
                }
            },
            ["paths"] = paths
        };

        return JsonSerializer.Serialize(doc, SpecJson);
    }

    private static Dictionary<string, object> Tag(string name, string description)
        => new() { ["name"] = name, ["description"] = description };

    private static Dictionary<string, object> Methods(params (string Method, object Operation)[] items)
    {
        var methods = new Dictionary<string, object>();
        foreach (var (method, operation) in items)
            methods[method] = operation;
        return methods;
    }

    private static Dictionary<string, object> Cid() => PathP("clientId", "客户端标识：昵称、wxid 或进程 ID");

    private static Dictionary<string, object> PathP(string name, string description) => new()
    {
        ["name"] = name,
        ["in"] = "path",
        ["required"] = true,
        ["description"] = description,
        ["schema"] = new Dictionary<string, object> { ["type"] = "string" }
    };

    private static Dictionary<string, object> QueryP(string name, string type, bool required, string description) => new()
    {
        ["name"] = name,
        ["in"] = "query",
        ["required"] = required,
        ["description"] = description,
        ["schema"] = new Dictionary<string, object> { ["type"] = type }
    };

    private static Dictionary<string, object> Body(params (string Name, string Type, bool Required, string Description)[] props)
    {
        var properties = new Dictionary<string, object>();
        var required = new List<string>();
        foreach (var (name, type, isRequired, description) in props)
        {
            properties[name] = new Dictionary<string, object>
            {
                ["type"] = type,
                ["description"] = description
            };
            if (isRequired) required.Add(name);
        }

        var schema = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = properties
        };
        if (required.Count > 0) schema["required"] = required.ToArray();
        return schema;
    }

    private static Dictionary<string, object> Op(
        string tag,
        string summary,
        object[] parameters = null,
        object requestBody = null,
        string description = null,
        bool sse = false)
    {
        var op = new Dictionary<string, object>
        {
            ["tags"] = new[] { tag },
            ["summary"] = summary
        };
        if (!string.IsNullOrEmpty(description)) op["description"] = description;
        if (parameters != null && parameters.Length > 0) op["parameters"] = parameters;

        if (requestBody != null)
        {
            op["requestBody"] = new Dictionary<string, object>
            {
                ["required"] = true,
                ["content"] = new Dictionary<string, object>
                {
                    ["application/json"] = new Dictionary<string, object> { ["schema"] = requestBody }
                }
            };
        }

        if (sse)
        {
            op["responses"] = new Dictionary<string, object>
            {
                ["200"] = new Dictionary<string, object>
                {
                    ["description"] = "SSE 事件流",
                    ["content"] = new Dictionary<string, object>
                    {
                        ["text/event-stream"] = new Dictionary<string, object>
                        {
                            ["schema"] = new Dictionary<string, object> { ["type"] = "string" }
                        }
                    }
                }
            };
        }
        else
        {
            op["responses"] = new Dictionary<string, object>
            {
                ["200"] = new Dictionary<string, object>
                {
                    ["description"] = "成功",
                    ["content"] = new Dictionary<string, object>
                    {
                        ["application/json"] = new Dictionary<string, object>
                        {
                            ["schema"] = new Dictionary<string, object> { ["type"] = "object" }
                        }
                    }
                },
                ["404"] = new Dictionary<string, object> { ["description"] = "客户端不存在" },
                ["503"] = new Dictionary<string, object> { ["description"] = "数据库未就绪" }
            };
        }

        return op;
    }

    private static Dictionary<string, object> Legacy(string summary, bool withClientId = false)
        => Op("兼容旧接口", summary,
            withClientId ? new object[] { Cid() } : null,
            description: "兼容旧连接器的字段别名（wxid / user_name / username / nick_name / nickname / show_name / local_type）。");

    #endregion

    #region 离线调试页面

    private const string UiHtml = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>WeChatAuto API 文档</title>
<style>
:root{--bg:#f6f7f9;--card:#fff;--line:#e4e7ec;--text:#1f2328;--muted:#6b7280;--brand:#2f6feb;--get:#2563eb;--post:#0f9d58;--ok:#0f9d58;--err:#d93025}
*{box-sizing:border-box}
body{margin:0;font:14px/1.6 -apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei",sans-serif;background:var(--bg);color:var(--text)}
header{position:sticky;top:0;z-index:10;display:flex;flex-wrap:wrap;gap:10px;align-items:center;padding:12px 20px;background:#fff;border-bottom:1px solid var(--line)}
header h1{margin:0;font-size:16px;font-weight:600}
header .spacer{flex:1}
header input,header select{padding:6px 10px;border:1px solid var(--line);border-radius:6px;font-size:13px;background:#fff;color:var(--text)}
header input#q{width:220px}
header a{color:var(--brand);text-decoration:none;font-size:13px}
main{display:flex;align-items:flex-start;gap:20px;padding:20px;max-width:1400px;margin:0 auto}
nav{position:sticky;top:74px;width:280px;flex:0 0 280px;max-height:calc(100vh - 94px);overflow:auto;background:#fff;border:1px solid var(--line);border-radius:10px;padding:10px}
nav .group{margin:10px 0 4px;font-size:12px;color:var(--muted);letter-spacing:.04em}
nav a{display:flex;gap:8px;align-items:center;padding:5px 8px;border-radius:6px;color:var(--text);text-decoration:none;font-size:13px}
nav a:hover{background:#eef2ff}
nav a.active{background:#e8efff;color:var(--brand)}
nav .p{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
section{flex:1;min-width:0}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;margin-bottom:14px;overflow:hidden}
.card .hd{display:flex;gap:10px;align-items:center;padding:12px 16px;border-bottom:1px solid var(--line);flex-wrap:wrap}
.m{font:600 11px/1 monospace;padding:4px 7px;border-radius:5px;color:#fff;letter-spacing:.06em}
.m.get{background:var(--get)}.m.post{background:var(--post)}
.path{font:13px/1.4 ui-monospace,Consolas,monospace;word-break:break-all}
.sum{color:var(--muted);font-size:13px}
.card .bd{padding:14px 16px}
.desc{color:var(--muted);font-size:13px;margin:0 0 10px;white-space:pre-wrap}
table{width:100%;border-collapse:collapse;font-size:13px}
th,td{text-align:left;padding:6px 8px;border-bottom:1px solid var(--line);vertical-align:top}
th{color:var(--muted);font-weight:500;font-size:12px}
td input{width:100%;padding:5px 8px;border:1px solid var(--line);border-radius:5px;font:13px ui-monospace,Consolas,monospace}
td textarea{width:100%;min-height:110px;padding:8px;border:1px solid var(--line);border-radius:6px;font:13px/1.5 ui-monospace,Consolas,monospace;resize:vertical}
.row{display:flex;gap:10px;align-items:center;margin-top:12px;flex-wrap:wrap}
button{padding:7px 16px;border:0;border-radius:6px;background:var(--brand);color:#fff;font-size:13px;cursor:pointer}
button.ghost{background:#fff;color:var(--brand);border:1px solid var(--brand)}
button:disabled{opacity:.55;cursor:not-allowed}
.res{margin-top:12px;display:none}
.res.show{display:block}
.res .meta{font-size:12px;color:var(--muted);margin-bottom:6px}
.res .meta b{font-weight:600}
.res .meta .s200{color:var(--ok)}.res .meta .serr{color:var(--err)}
pre{margin:0;padding:10px 12px;background:#0f172a;color:#e2e8f0;border-radius:8px;overflow:auto;max-height:420px;font:12.5px/1.55 ui-monospace,Consolas,monospace}
.hint{font-size:12.5px;color:var(--muted);background:#fffbe6;border:1px solid #ffe58f;border-radius:6px;padding:8px 10px;margin-top:10px}
code{background:#eef1f5;padding:1px 5px;border-radius:4px;font-family:ui-monospace,Consolas,monospace;font-size:12.5px}
@media(max-width:900px){main{flex-direction:column;padding:12px}nav{position:static;width:100%;flex:auto;max-height:none}}
</style>
</head>
<body>
<header>
  <h1>WeChatAuto HTTP API</h1>
  <span class="sum" id="ver"></span>
  <span class="sum" id="base"></span>
  <span class="spacer"></span>
  <input id="q" placeholder="搜索接口 / 路径">
  <input id="key" placeholder="X-API-Key（可选）" style="width:190px">
  <a href="/swagger/v1/swagger.json" target="_blank">swagger.json</a>
</header>
<main>
  <nav id="nav"></nav>
  <section id="content"></section>
</main>
<script>
const SPEC = '/swagger/v1/swagger.json';
const SSEC = new Set(['实时推送']);
let spec = null;

const keyInput = document.getElementById('key');
keyInput.value = localStorage.getItem('wxapi_key') || '';
keyInput.addEventListener('change', () => localStorage.setItem('wxapi_key', keyInput.value.trim()));

const esc = s => String(s == null ? '' : s).replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));

function sampleBody(schema){
  if(!schema || schema.type !== 'object' || !schema.properties) return '{}';
  const o = {};
  for(const [k,v] of Object.entries(schema.properties)){
    o[k] = v.type === 'array' ? [] : v.type === 'integer' ? 0 : v.type === 'boolean' ? false : '';
  }
  return JSON.stringify(o, null, 2);
}

function isSse(op){ return (op.tags || []).some(t => SSEC.has(t)); }

function render(){
  const nav = document.getElementById('nav');
  const content = document.getElementById('content');
  nav.innerHTML = '';
  content.innerHTML = '';
  const q = document.getElementById('q').value.trim().toLowerCase();

  for(const tag of (spec.tags || [])){
    const items = [];
    for(const [path, methods] of Object.entries(spec.paths || {})){
      for(const [method, op] of Object.entries(methods)){
        if(!(op.tags || []).includes(tag.name)) continue;
        if(q && !(path.toLowerCase().includes(q) || (op.summary||'').toLowerCase().includes(q))) continue;
        items.push({path, method, op});
      }
    }
    if(!items.length) continue;

    const h = document.createElement('div');
    h.className = 'group';
    h.textContent = tag.name;
    nav.appendChild(h);

    for(const it of items){
      const a = document.createElement('a');
      const id = 'op-' + it.method + '-' + it.path.replace(/[^a-zA-Z0-9]/g, '_');
      a.href = '#' + id;
      a.innerHTML = '<span class="m ' + it.method + '">' + it.method.toUpperCase() + '</span><span class="p">' + esc(it.path) + '</span>';
      nav.appendChild(a);
      content.appendChild(card(it, id));
    }
  }
  if(!content.children.length) content.innerHTML = '<div class="card"><div class="bd">没有匹配的接口。</div></div>';
}

function card(it, id){
  const {path, method, op} = it;
  const el = document.createElement('div');
  el.className = 'card';
  el.id = id;

  const params = op.parameters || [];
  let paramHtml = '';
  if(params.length){
    paramHtml = '<table><thead><tr><th style="width:180px">参数</th><th style="width:70px">位置</th><th>值</th><th style="width:46px">必填</th></tr></thead><tbody>';
    for(const p of params){
      paramHtml += '<tr><td><code>' + esc(p.name) + '</code><div class="sum">' + esc(p.description || '') + '</div></td>' +
        '<td>' + esc(p.in) + '</td>' +
        '<td><input data-param="' + esc(p.name) + '" data-in="' + esc(p.in) + '" placeholder="' + esc(p.description || '') + '"></td>' +
        '<td>' + (p.required ? '是' : '') + '</td></tr>';
    }
    paramHtml += '</tbody></table>';
  }

  const bodySchema = op.requestBody && op.requestBody.content && op.requestBody.content['application/json']
    ? op.requestBody.content['application/json'].schema : null;
  const bodyHtml = bodySchema
    ? '<div style="margin-top:12px"><div class="sum">请求体（application/json）</div><textarea data-body>' + esc(sampleBody(bodySchema)) + '</textarea></div>'
    : '';

  el.innerHTML =
    '<div class="hd"><span class="m ' + method + '">' + method.toUpperCase() + '</span>' +
    '<span class="path">' + esc(path) + '</span><span class="spacer" style="flex:1"></span>' +
    '<span class="sum">' + esc(op.summary || '') + '</span></div>' +
    '<div class="bd">' +
    (op.description ? '<p class="desc">' + esc(op.description) + '</p>' : '') +
    paramHtml + bodyHtml +
    (isSse(op)
      ? '<div class="hint">该接口是 SSE 长连接，浏览器请用 <code>EventSource</code> 订阅：<br><code>const es = new EventSource("' + esc(path) + '")</code><br>命令行：<code>curl -N http://127.0.0.1:5000' + esc(path) + '</code></div>'
      : '<div class="row"><button>发送请求</button><button class="ghost" data-fill>填充 clientId</button></div>' +
        '<div class="res"><div class="meta"></div><pre></pre></div>') +
    '</div>';

  if(!isSse(op)){
    el.querySelector('button').addEventListener('click', () => send(el, path, method, op));
    el.querySelector('[data-fill]').addEventListener('click', () => {
      const input = el.querySelector('[data-param="clientId"]');
      if(input){ input.value = localStorage.getItem('wxapi_client') || ''; input.focus(); }
    });
    const cidInput = el.querySelector('[data-param="clientId"]');
    if(cidInput) cidInput.addEventListener('change', () => localStorage.setItem('wxapi_client', cidInput.value.trim()));
  }
  return el;
}

async function send(el, path, method, op){
  const btn = el.querySelector('button');
  let url = path;
  const qs = new URLSearchParams();
  for(const input of el.querySelectorAll('[data-param]')){
    const name = input.dataset.param, loc = input.dataset.in, val = input.value.trim();
    if(loc === 'path') url = url.replace('{' + name + '}', encodeURIComponent(val));
    else if(val) qs.append(name, val);
  }
  if([...qs].length) url += '?' + qs.toString();

  const headers = {};
  const key = document.getElementById('key').value.trim();
  if(key) headers['X-API-Key'] = key;
  const bodyEl = el.querySelector('[data-body]');
  if(bodyEl && bodyEl.value.trim()){
    headers['Content-Type'] = 'application/json';
  }

  const res = el.querySelector('.res');
  res.classList.add('show');
  const meta = res.querySelector('.meta');
  const pre = res.querySelector('pre');

  const missing = url.match(/\{[^}]+\}/);
  if(missing){
    meta.innerHTML = '<b class="serr">请先填写路径参数 ' + esc(missing[0]) + '</b>';
    pre.textContent = '';
    return;
  }

  meta.textContent = '请求中…';
  pre.textContent = '';
  btn.disabled = true;

  const t0 = performance.now();
  try{
    const r = await fetch(url, {
      method: method.toUpperCase(),
      headers,
      body: bodyEl && bodyEl.value.trim() ? bodyEl.value : undefined
    });
    const text = await r.text();
    const ms = Math.round(performance.now() - t0);
    let pretty = text;
    try{ pretty = JSON.stringify(JSON.parse(text), null, 2); }catch{}
    meta.innerHTML = '<b class="' + (r.ok ? 's200' : 'serr') + '">' + r.status + ' ' + esc(r.statusText) + '</b> · ' + ms + ' ms · ' + text.length + ' bytes';
    pre.textContent = pretty;
  }catch(e){
    const ms = Math.round(performance.now() - t0);
    meta.innerHTML = '<b class="serr">请求失败</b> · ' + ms + ' ms';
    pre.textContent = String(e);
  }finally{
    btn.disabled = false;
  }
}

document.getElementById('q').addEventListener('input', () => render());

fetch(SPEC).then(r => r.json()).then(s => {
  spec = s;
  document.getElementById('ver').textContent = 'v' + ((s.info && s.info.version) || '');
  document.getElementById('base').textContent = location.origin;
  render();
}).catch(e => {
  document.getElementById('content').innerHTML = '<div class="card"><div class="bd">加载 ' + SPEC + ' 失败：' + esc(e) + '</div></div>';
});
</script>
</body>
</html>
""";

    #endregion
}
