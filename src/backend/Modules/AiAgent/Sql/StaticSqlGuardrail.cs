namespace SmeAssistant.Modules.AiAgent.Sql;

public sealed record SqlGuardrailResult(
    bool IsAllowed,
    string SanitizedSql,
    string? RejectionReason = null);

public interface IStaticSqlGuardrail
{
    SqlGuardrailResult Validate(string sql, IReadOnlySet<string> allowedViews);
}

/// <summary>
/// Layer 2 Static SQL Guardrail: tokenizes SQL safely, rejects comments/multi-statements/DDL/DML/
/// escape-string tricks/system objects, and enforces scoped CTE & FROM/JOIN view allowlisting.
/// </summary>
public sealed class StaticSqlGuardrail : IStaticSqlGuardrail
{
    private static readonly HashSet<string> BlockedKeywordsAndFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT",
        "UPDATE",
        "DELETE",
        "DROP",
        "ALTER",
        "TRUNCATE",
        "GRANT",
        "REVOKE",
        "COPY",
        "CREATE",
        "SET",
        "RESET",
        "EXECUTE",
        "CALL",
        "DO",
        "LOCK",
        "VACUUM",
        "ANALYZE",
        "MERGE",
        "INTO",
        "EXPLAIN",
        "PREPARE",
        "DEALLOCATE",
        "LISTEN",
        "NOTIFY",
        "UNLISTEN",
        "DISCARD",
        "CLUSTER",
        "REINDEX",
        "COMMENT",
        "PRAGMA",
        "ATTACH",
        "DETACH",
        "REPLACE",
        "UESCAPE",
        "pg_catalog",
        "information_schema",
        "pg_roles",
        "pg_stat",
        "pg_sleep",
        "dblink",
        "lo_import",
        "lo_export",
        "set_config",
        "current_setting",
        "current_database",
        "current_schema",
        "current_schemas",
        "inet_server_addr",
        "inet_server_port",
        "inet_client_addr",
        "inet_client_port",
        "txid_current",
        "query_to_xml",
        "query_to_xmlschema",
        "query_to_xml_and_xmlschema",
        "table_to_xml",
        "table_to_xmlschema",
        "table_to_xml_and_xmlschema",
        "cursor_to_xml",
        "cursor_to_xmlschema",
        "database_to_xml",
        "database_to_xmlschema",
        "database_to_xml_and_xmlschema",
        "schema_to_xml",
        "schema_to_xmlschema",
        "schema_to_xml_and_xmlschema",
        "sqlite_master",
        "sqlite_schema",
        "sqlite_temp_master",
        "sqlite_temp_schema"
    };

    private static readonly string[] BlockedPrefixes =
    [
        "pg_",
        "dblink",
        "lo_",
        "sqlite_"
    ];

    private static readonly HashSet<string> JoinModifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "NATURAL",
        "INNER",
        "LEFT",
        "RIGHT",
        "FULL",
        "CROSS",
        "OUTER"
    };

    private static readonly HashSet<string> QueryClauseBoundaryKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "FROM",
        "WHERE",
        "GROUP",
        "HAVING",
        "WINDOW",
        "ORDER",
        "LIMIT",
        "OFFSET",
        "FETCH",
        "FOR",
        "UNION",
        "INTERSECT",
        "EXCEPT",
        "ON",
        "USING",
        "JOIN",
        "NATURAL",
        "INNER",
        "LEFT",
        "RIGHT",
        "FULL",
        "CROSS",
        "OUTER"
    };

    public SqlGuardrailResult Validate(string sql, IReadOnlySet<string> allowedViews)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return Reject("SQL query cannot be empty or whitespace.");
        }

        if (allowedViews is null || allowedViews.Count == 0)
        {
            return Reject("Caller role does not have access to any analytical views.");
        }

        if (!TryTokenize(sql, out var tokens, out var sanitizedSql, out var tokenError))
        {
            return Reject(tokenError!);
        }

        if (tokens.Count == 0)
        {
            return Reject("SQL query is empty.");
        }

        if (!IsWord(tokens[0], "SELECT") && !IsWord(tokens[0], "WITH"))
        {
            return Reject("SQL query must start with SELECT or WITH.");
        }

        foreach (var token in tokens)
        {
            if (token.Kind is not (TokenKind.Word or TokenKind.QuotedIdentifier))
            {
                continue;
            }

            if (IsBlockedIdentifier(token.Text))
            {
                return Reject($"Disallowed SQL keyword or system identifier '{token.Text}'.");
            }
        }

        var index = 0;
        var rootCtes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryParseQueryBlock(tokens, ref index, rootCtes, allowedViews, out var parseError))
        {
            return Reject(parseError!);
        }

        if (index != tokens.Count)
        {
            return Reject($"Unexpected trailing SQL token '{tokens[index].Text}'.");
        }

        return new SqlGuardrailResult(true, sanitizedSql);
    }

    private static SqlGuardrailResult Reject(string reason)
        => new(false, string.Empty, reason);

    private static bool IsBlockedIdentifier(string text)
    {
        if (BlockedKeywordsAndFunctions.Contains(text))
        {
            return true;
        }

        foreach (var prefix in BlockedPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (text.Contains("_to_xml", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool TryTokenize(
        string sql,
        out List<SqlToken> tokens,
        out string sanitizedSql,
        out string? error)
    {
        tokens = [];
        sanitizedSql = string.Empty;
        error = null;

        var trimmed = sql.Trim();
        var len = trimmed.Length;
        var i = 0;
        var trailingSemicolonIndex = -1;

        while (i < len)
        {
            var c = trimmed[i];

            if (c == '\0')
            {
                error = "NUL characters are not allowed in SQL.";
                return false;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < len && trimmed[i + 1] == '-')
            {
                error = "SQL line comments ('--') are not allowed.";
                return false;
            }

            if (c == '/' && i + 1 < len && trimmed[i + 1] == '*')
            {
                error = "SQL block comments ('/*') are not allowed.";
                return false;
            }

            if (c == '*' && i + 1 < len && trimmed[i + 1] == '/')
            {
                error = "SQL block comments ('*/') are not allowed.";
                return false;
            }

            if (c == '$')
            {
                error = "Dollar-quoted strings and positional parameters ('$') are not allowed.";
                return false;
            }

            if (c == '\\')
            {
                error = "Backslash characters outside string literals are not allowed.";
                return false;
            }

            if (c == ';')
            {
                if (trailingSemicolonIndex >= 0)
                {
                    error = "Multiple SQL statements (';') are not allowed.";
                    return false;
                }

                // Ensure nothing non-whitespace follows this trailing semicolon.
                for (var j = i + 1; j < len; j++)
                {
                    if (!char.IsWhiteSpace(trimmed[j]))
                    {
                        error = "Multi-statement SQL queries (';') are not allowed.";
                        return false;
                    }
                }

                trailingSemicolonIndex = i;
                i++;
                continue;
            }

            if (c == '\'')
            {
                i++;
                var closed = false;
                while (i < len)
                {
                    if (trimmed[i] == '\'')
                    {
                        if (i + 1 < len && trimmed[i + 1] == '\'')
                        {
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    i++;
                }

                if (!closed)
                {
                    error = "Unterminated string literal.";
                    return false;
                }

                tokens.Add(new SqlToken(TokenKind.StringLiteral, "'...'"));
                continue;
            }

            if (c == '"')
            {
                i++;
                var start = i;
                var ident = new System.Text.StringBuilder();
                var closed = false;
                while (i < len)
                {
                    if (trimmed[i] == '\\')
                    {
                        error = "Backslash characters inside quoted identifiers are not allowed.";
                        return false;
                    }

                    if (trimmed[i] == '"')
                    {
                        if (i + 1 < len && trimmed[i + 1] == '"')
                        {
                            ident.Append('"');
                            i += 2;
                            continue;
                        }

                        i++;
                        closed = true;
                        break;
                    }

                    ident.Append(trimmed[i]);
                    i++;
                }

                if (!closed || ident.Length == 0 || start == i)
                {
                    error = "Invalid or unterminated quoted identifier.";
                    return false;
                }

                tokens.Add(new SqlToken(TokenKind.QuotedIdentifier, ident.ToString()));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < len && (char.IsLetterOrDigit(trimmed[i]) || trimmed[i] == '_'))
                {
                    i++;
                }

                if (i < len && trimmed[i] == '$')
                {
                    error = "Identifiers containing '$' are not allowed.";
                    return false;
                }

                var word = trimmed[start..i];
                if (i < len &&
                    (trimmed[i] == '\'' ||
                     trimmed[i] == '"' ||
                     (trimmed[i] == '&' && i + 1 < len && (trimmed[i + 1] == '\'' || trimmed[i + 1] == '"'))))
                {
                    error = $"Prefixed string or identifier literals ('{word}...') are not allowed.";
                    return false;
                }

                tokens.Add(new SqlToken(TokenKind.Word, word));
                continue;
            }

            if (char.IsDigit(c))
            {
                var start = i;
                while (i < len && char.IsDigit(trimmed[i]))
                {
                    i++;
                }

                if (i < len && trimmed[i] == '.' && i + 1 < len && char.IsDigit(trimmed[i + 1]))
                {
                    i++;
                    while (i < len && char.IsDigit(trimmed[i]))
                    {
                        i++;
                    }
                }

                tokens.Add(new SqlToken(TokenKind.Number, trimmed[start..i]));
                continue;
            }

            if (i + 1 < len)
            {
                var twoChar = trimmed.Substring(i, 2);
                if (twoChar is "::" or "<>" or "!=" or "<=" or ">=" or "||")
                {
                    tokens.Add(new SqlToken(TokenKind.Symbol, twoChar));
                    i += 2;
                    continue;
                }
            }

            tokens.Add(new SqlToken(TokenKind.Symbol, c.ToString()));
            i++;
        }

        sanitizedSql = trailingSemicolonIndex >= 0
            ? trimmed[..trailingSemicolonIndex].TrimEnd()
            : trimmed;
        return true;
    }

    private static bool TryParseQueryBlock(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> outerCtes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;
        var scopedCtes = new HashSet<string>(outerCtes, StringComparer.OrdinalIgnoreCase);

        if (index < tokens.Count && IsWord(tokens[index], "WITH"))
        {
            index++;
            var isRecursive = false;
            if (index < tokens.Count && IsWord(tokens[index], "RECURSIVE"))
            {
                isRecursive = true;
                index++;
            }

            while (true)
            {
                if (index >= tokens.Count || !IsIdentifier(tokens[index]))
                {
                    error = "Expected CTE name after WITH.";
                    return false;
                }

                var cteName = tokens[index].Text;
                index++;

                // Optional CTE column list: cte_name(c1, c2)
                if (index < tokens.Count && IsSymbol(tokens[index], "("))
                {
                    if (!SkipBalancedParens(tokens, ref index, scopedCtes, allowedViews, out error))
                    {
                        return false;
                    }
                }

                if (index >= tokens.Count || !IsWord(tokens[index], "AS"))
                {
                    error = $"Expected AS in CTE '{cteName}'.";
                    return false;
                }

                index++;

                // Optional PostgreSQL [NOT] MATERIALIZED
                if (index < tokens.Count && IsWord(tokens[index], "NOT"))
                {
                    index++;
                }

                if (index < tokens.Count && IsWord(tokens[index], "MATERIALIZED"))
                {
                    index++;
                }

                if (index >= tokens.Count || !IsSymbol(tokens[index], "("))
                {
                    error = $"Expected '(' opening CTE '{cteName}'.";
                    return false;
                }

                index++; // consume '('
                var cteBodyScope = new HashSet<string>(scopedCtes, StringComparer.OrdinalIgnoreCase);
                if (isRecursive)
                {
                    cteBodyScope.Add(cteName);
                }

                if (!TryParseQueryBlock(tokens, ref index, cteBodyScope, allowedViews, out error))
                {
                    return false;
                }

                if (index >= tokens.Count || !IsSymbol(tokens[index], ")"))
                {
                    error = $"Expected ')' closing CTE '{cteName}'.";
                    return false;
                }

                index++; // consume ')'
                scopedCtes.Add(cteName);

                if (index < tokens.Count && IsSymbol(tokens[index], ","))
                {
                    index++;
                    continue;
                }

                break;
            }
        }

        // Parse one or more set-operation branches (SELECT ... or (QueryBlock))
        while (true)
        {
            if (index >= tokens.Count)
            {
                error = "Expected SELECT query body.";
                return false;
            }

            if (IsSymbol(tokens[index], "("))
            {
                index++;
                if (!TryParseQueryBlock(tokens, ref index, scopedCtes, allowedViews, out error))
                {
                    return false;
                }

                if (index >= tokens.Count || !IsSymbol(tokens[index], ")"))
                {
                    error = "Expected matching ')' in query.";
                    return false;
                }

                index++;

                if (!ScanRemainingSelectClauses(tokens, ref index, scopedCtes, allowedViews, out error))
                {
                    return false;
                }
            }
            else if (IsWord(tokens[index], "SELECT"))
            {
                index++;
                if (!TryParseSelectStatement(tokens, ref index, scopedCtes, allowedViews, out error))
                {
                    return false;
                }
            }
            else
            {
                error = $"Expected SELECT or '(' in query, found '{tokens[index].Text}'.";
                return false;
            }

            if (index < tokens.Count &&
                (IsWord(tokens[index], "UNION") || IsWord(tokens[index], "INTERSECT") || IsWord(tokens[index], "EXCEPT")))
            {
                index++;
                if (index < tokens.Count && (IsWord(tokens[index], "ALL") || IsWord(tokens[index], "DISTINCT")))
                {
                    index++;
                }

                continue;
            }

            break;
        }

        return true;
    }

    private static bool TryParseSelectStatement(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        // Scan projection list until FROM or clause boundary or closing ')' or EOF.
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (IsSymbol(token, ")"))
            {
                return true;
            }

            if (IsWord(token, "FROM"))
            {
                index++;
                if (!TryParseFromList(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                break;
            }

            if (IsWord(token, "WHERE") ||
                IsWord(token, "GROUP") ||
                IsWord(token, "HAVING") ||
                IsWord(token, "WINDOW") ||
                IsWord(token, "ORDER") ||
                IsWord(token, "LIMIT") ||
                IsWord(token, "OFFSET") ||
                IsWord(token, "FETCH") ||
                IsWord(token, "FOR") ||
                IsWord(token, "UNION") ||
                IsWord(token, "INTERSECT") ||
                IsWord(token, "EXCEPT"))
            {
                break;
            }

            if (IsSymbol(token, "("))
            {
                if (!ConsumeExpressionParens(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                continue;
            }

            index++;
        }

        return ScanRemainingSelectClauses(tokens, ref index, ctes, allowedViews, out error);
    }

    private static bool ScanRemainingSelectClauses(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (IsSymbol(token, ")") ||
                IsWord(token, "UNION") ||
                IsWord(token, "INTERSECT") ||
                IsWord(token, "EXCEPT"))
            {
                return true;
            }

            if (IsSymbol(token, "("))
            {
                if (!ConsumeExpressionParens(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                continue;
            }

            index++;
        }

        return true;
    }

    private static bool TryParseFromList(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        while (true)
        {
            if (!TryParseFromItem(tokens, ref index, ctes, allowedViews, out error))
            {
                return false;
            }

            while (true)
            {
                if (index >= tokens.Count)
                {
                    return true;
                }

                if (IsSymbol(tokens[index], ","))
                {
                    index++;
                    break; // Parse next comma-joined FromItem
                }

                if (IsJoinStart(tokens, index))
                {
                    while (index < tokens.Count && JoinModifiers.Contains(tokens[index].Text))
                    {
                        index++;
                    }

                    if (index >= tokens.Count || !IsWord(tokens[index], "JOIN"))
                    {
                        error = "Expected JOIN keyword after join modifier.";
                        return false;
                    }

                    index++; // consume JOIN
                    if (!TryParseFromItem(tokens, ref index, ctes, allowedViews, out error))
                    {
                        return false;
                    }

                    if (index < tokens.Count && IsWord(tokens[index], "ON"))
                    {
                        index++;
                        if (!ScanJoinOnExpression(tokens, ref index, ctes, allowedViews, out error))
                        {
                            return false;
                        }
                    }
                    else if (index < tokens.Count && IsWord(tokens[index], "USING"))
                    {
                        index++;
                        if (index >= tokens.Count || !IsSymbol(tokens[index], "("))
                        {
                            error = "Expected '(' after USING.";
                            return false;
                        }

                        if (!SkipBalancedParens(tokens, ref index, ctes, allowedViews, out error))
                        {
                            return false;
                        }
                    }

                    continue;
                }

                return true;
            }
        }
    }

    private static bool TryParseFromItem(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        while (index < tokens.Count && (IsWord(tokens[index], "LATERAL") || IsWord(tokens[index], "ONLY")))
        {
            index++;
        }

        if (index >= tokens.Count)
        {
            error = "Expected table or view name in FROM/JOIN clause.";
            return false;
        }

        if (IsSymbol(tokens[index], "("))
        {
            if (IsSubqueryStart(tokens, index))
            {
                index++; // consume '('
                if (!TryParseQueryBlock(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                if (index >= tokens.Count || !IsSymbol(tokens[index], ")"))
                {
                    error = "Expected ')' closing subquery in FROM/JOIN clause.";
                    return false;
                }

                index++;
            }
            else
            {
                // Parenthesized join expression: (vw_a JOIN vw_b ON ...)
                index++; // consume '('
                if (!TryParseFromList(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                if (index >= tokens.Count || !IsSymbol(tokens[index], ")"))
                {
                    error = "Expected ')' closing parenthesized FROM expression.";
                    return false;
                }

                index++;
            }

            return ConsumeOptionalAlias(tokens, ref index, ctes, allowedViews, out error);
        }

        if (!IsIdentifier(tokens[index]))
        {
            error = $"Expected relation identifier in FROM/JOIN clause, found '{tokens[index].Text}'.";
            return false;
        }

        var firstIdent = tokens[index].Text;
        index++;

        if (index < tokens.Count && IsSymbol(tokens[index], "."))
        {
            index++; // consume '.'
            if (index >= tokens.Count || !IsIdentifier(tokens[index]))
            {
                error = $"Expected relation name after '{firstIdent}.'.";
                return false;
            }

            var secondIdent = tokens[index].Text;
            index++;

            if (!string.Equals(firstIdent, "public", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Schema-qualified relation '{firstIdent}.{secondIdent}' is not allowed.";
                return false;
            }

            if (index < tokens.Count && IsSymbol(tokens[index], "("))
            {
                error = $"Function call '{firstIdent}.{secondIdent}(...)' is not allowed in FROM/JOIN clause.";
                return false;
            }

            if (!allowedViews.Contains(secondIdent))
            {
                error = $"Relation '{firstIdent}.{secondIdent}' is not in the allowed analytical views for this role.";
                return false;
            }
        }
        else
        {
            if (index < tokens.Count && IsSymbol(tokens[index], "("))
            {
                error = $"Table-valued function '{firstIdent}(...)' is not allowed in FROM/JOIN clause.";
                return false;
            }

            if (!ctes.Contains(firstIdent) && !allowedViews.Contains(firstIdent))
            {
                error = $"Relation '{firstIdent}' is not in the allowed analytical views for this role.";
                return false;
            }
        }

        return ConsumeOptionalAlias(tokens, ref index, ctes, allowedViews, out error);
    }

    private static bool ConsumeOptionalAlias(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        if (index < tokens.Count && IsWord(tokens[index], "AS"))
        {
            index++;
            if (index >= tokens.Count || !IsIdentifier(tokens[index]))
            {
                error = "Expected alias identifier after AS.";
                return false;
            }

            index++;
        }
        else if (index < tokens.Count &&
                 IsIdentifier(tokens[index]) &&
                 !QueryClauseBoundaryKeywords.Contains(tokens[index].Text))
        {
            index++;
        }

        // Optional column alias list: AS alias(c1, c2)
        if (index < tokens.Count && IsSymbol(tokens[index], "("))
        {
            if (!SkipBalancedParens(tokens, ref index, ctes, allowedViews, out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ScanJoinOnExpression(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (IsSymbol(token, ")") ||
                IsSymbol(token, ",") ||
                IsJoinStart(tokens, index) ||
                IsWord(token, "WHERE") ||
                IsWord(token, "GROUP") ||
                IsWord(token, "HAVING") ||
                IsWord(token, "WINDOW") ||
                IsWord(token, "ORDER") ||
                IsWord(token, "LIMIT") ||
                IsWord(token, "OFFSET") ||
                IsWord(token, "FETCH") ||
                IsWord(token, "FOR") ||
                IsWord(token, "UNION") ||
                IsWord(token, "INTERSECT") ||
                IsWord(token, "EXCEPT"))
            {
                return true;
            }

            if (IsSymbol(token, "("))
            {
                if (!ConsumeExpressionParens(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                continue;
            }

            index++;
        }

        return true;
    }

    private static bool ConsumeExpressionParens(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;

        if (IsSubqueryStart(tokens, index))
        {
            index++; // consume '('
            if (!TryParseQueryBlock(tokens, ref index, ctes, allowedViews, out error))
            {
                return false;
            }

            if (index >= tokens.Count || !IsSymbol(tokens[index], ")"))
            {
                error = "Expected ')' closing subquery.";
                return false;
            }

            index++;
            return true;
        }

        return SkipBalancedParens(tokens, ref index, ctes, allowedViews, out error);
    }

    private static bool SkipBalancedParens(
        List<SqlToken> tokens,
        ref int index,
        IReadOnlySet<string> ctes,
        IReadOnlySet<string> allowedViews,
        out string? error)
    {
        error = null;
        if (index >= tokens.Count || !IsSymbol(tokens[index], "("))
        {
            error = "Expected '('.";
            return false;
        }

        index++; // consume '('
        while (index < tokens.Count)
        {
            if (IsSymbol(tokens[index], ")"))
            {
                index++;
                return true;
            }

            if (IsSymbol(tokens[index], "("))
            {
                if (!ConsumeExpressionParens(tokens, ref index, ctes, allowedViews, out error))
                {
                    return false;
                }

                continue;
            }

            index++;
        }

        error = "Unbalanced parentheses in SQL query.";
        return false;
    }

    private static bool IsSubqueryStart(List<SqlToken> tokens, int openParenIndex)
    {
        var i = openParenIndex + 1;
        while (i < tokens.Count && IsSymbol(tokens[i], "("))
        {
            i++;
        }

        return i < tokens.Count && (IsWord(tokens[i], "SELECT") || IsWord(tokens[i], "WITH"));
    }

    private static bool IsJoinStart(List<SqlToken> tokens, int index)
    {
        if (index >= tokens.Count)
        {
            return false;
        }

        if (IsWord(tokens[index], "JOIN"))
        {
            return true;
        }

        var probe = index;
        while (probe < tokens.Count && JoinModifiers.Contains(tokens[probe].Text) && tokens[probe].Kind == TokenKind.Word)
        {
            probe++;
        }

        return probe > index && probe < tokens.Count && IsWord(tokens[probe], "JOIN");
    }

    private static bool IsIdentifier(SqlToken token)
        => token.Kind is TokenKind.Word or TokenKind.QuotedIdentifier;

    private static bool IsWord(SqlToken token, string word)
        => token.Kind == TokenKind.Word && string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase);

    private static bool IsSymbol(SqlToken token, string symbol)
        => token.Kind == TokenKind.Symbol && string.Equals(token.Text, symbol, StringComparison.Ordinal);

    private enum TokenKind
    {
        Word,
        QuotedIdentifier,
        StringLiteral,
        Number,
        Symbol
    }

    private readonly record struct SqlToken(TokenKind Kind, string Text);
}
