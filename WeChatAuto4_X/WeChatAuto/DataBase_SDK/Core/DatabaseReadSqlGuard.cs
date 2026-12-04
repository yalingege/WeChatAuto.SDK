using System;
using System.Text.RegularExpressions;

namespace WeChatAuto.DataBase_SDK.Core
{
    /// <summary>
    /// Database Read 所有自定义 SQL 的统一只读校验：只接受 SELECT / WITH ... SELECT，
    /// 并拒绝任何写操作关键字。
    /// </summary>
    internal static class DatabaseReadSqlGuard
    {
        private static readonly Regex AfterSemicolonWrite = new Regex(
            @";\s*(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|REPLACE|TRUNCATE|ATTACH|DETACH|VACUUM|PRAGMA|GRANT|REVOKE)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AnyWrite = new Regex(
            @"\b(INSERT|UPDATE|DELETE|DROP|ALTER|CREATE|REPLACE|TRUNCATE|ATTACH|DETACH|VACUUM|PRAGMA|GRANT|REVOKE)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string EnsureReadOnly(string sql, string parameterName = "sql")
        {
            if (string.IsNullOrWhiteSpace(sql))
                throw new ArgumentException("SQL 不能为空", parameterName);

            var head = sql.TrimStart();
            if (!head.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase) &&
                !head.StartsWith("WITH ", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("只允许只读 SQL（SELECT / WITH ... SELECT）。", parameterName);

            if (AfterSemicolonWrite.IsMatch(sql) || AnyWrite.IsMatch(sql))
                throw new ArgumentException("SQL 中包含写操作，已拒绝执行。", parameterName);

            return sql;
        }
    }
}
