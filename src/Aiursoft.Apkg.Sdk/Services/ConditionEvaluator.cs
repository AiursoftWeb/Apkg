namespace Aiursoft.Apkg.Sdk.Services;

/// <summary>
/// Evaluates MSBuild-style conditions used in .aosproj files.
/// Supported syntax:
///   '$(Property)' == 'value'
///   '$(Property)' != 'value'
///   &lt;expr&gt; and &lt;expr&gt; (arbitrary chaining, higher precedence than 'or')
///   &lt;expr&gt; or &lt;expr&gt;  (arbitrary chaining, lower precedence than 'and')
///   (&lt;expr&gt;)           (optional parenthesis grouping)
/// Absent condition (null/empty) always evaluates to true.
/// </summary>
public class ConditionEvaluator
{
    /// <summary>
    /// Evaluates a condition string against a set of build properties.
    /// </summary>
    /// <param name="condition">The condition text, e.g. "'$(Suite)' == 'jammy' and '$(Arch)' == 'amd64'"</param>
    /// <param name="properties">Key-value pairs for substitution, e.g. {"Suite","jammy"}</param>
    public bool Evaluate(string? condition, IReadOnlyDictionary<string, string> properties)
    {
        if (string.IsNullOrWhiteSpace(condition))
            return true;

        // Substitute $(Property) references once before parsing operators.
        var expr = condition.Trim();
        foreach (var (key, value) in properties)
            expr = expr.Replace($"$({key})", value, StringComparison.OrdinalIgnoreCase);

        ValidateParentheses(expr);
        return EvaluateExpression(expr);
    }

    private static bool EvaluateExpression(string expr)
    {
        expr = StripOuterParentheses(expr.Trim());

        // Split by 'or' (lowest precedence) recursively so 3+ clauses work.
        var orIdx = FindOperator(expr, " or ");
        if (orIdx >= 0)
            return EvaluateExpression(expr[..orIdx]) || EvaluateExpression(expr[(orIdx + 4)..]);

        // Split by 'and' recursively so 3+ clauses work.
        var andIdx = FindOperator(expr, " and ");
        if (andIdx >= 0)
            return EvaluateExpression(expr[..andIdx]) && EvaluateExpression(expr[(andIdx + 5)..]);

        return EvaluateOne(expr);
    }

    private static bool EvaluateOne(string expr)
    {
        expr = expr.Trim();

        if (expr.Contains("=="))
        {
            var idx = expr.IndexOf("==", StringComparison.Ordinal);
            return string.Equals(
                Unquote(expr[..idx]),
                Unquote(expr[(idx + 2)..]),
                StringComparison.OrdinalIgnoreCase);
        }

        if (expr.Contains("!="))
        {
            var idx = expr.IndexOf("!=", StringComparison.Ordinal);
            return !string.Equals(
                Unquote(expr[..idx]),
                Unquote(expr[(idx + 2)..]),
                StringComparison.OrdinalIgnoreCase);
        }

        throw new InvalidOperationException(
            $"Unsupported condition syntax: '{expr}'. Only '==', '!=', 'and', 'or' are supported.");
    }

    private static void ValidateParentheses(string expr)
    {
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var depth = 0;

        foreach (var ch in expr)
        {
            if (ch == '\'' && !inDoubleQuote)
                inSingleQuote = !inSingleQuote;
            else if (ch == '"' && !inSingleQuote)
                inDoubleQuote = !inDoubleQuote;
            else if (!inSingleQuote && !inDoubleQuote)
            {
                if (ch == '(') depth++;
                else if (ch == ')')
                {
                    depth--;
                    if (depth < 0)
                        throw new InvalidOperationException($"Unbalanced parentheses in condition: '{expr}'.");
                }
            }
        }

        if (depth != 0)
            throw new InvalidOperationException($"Unbalanced parentheses in condition: '{expr}'.");
    }

    private static string StripOuterParentheses(string expr)
    {
        while (expr.Length >= 2 && expr[0] == '(' && expr[^1] == ')')
        {
            var inSingleQuote = false;
            var inDoubleQuote = false;
            var depth = 0;
            var wrapsEntireExpression = true;

            for (var i = 0; i < expr.Length; i++)
            {
                var ch = expr[i];
                if (ch == '\'' && !inDoubleQuote)
                    inSingleQuote = !inSingleQuote;
                else if (ch == '"' && !inSingleQuote)
                    inDoubleQuote = !inDoubleQuote;
                else if (!inSingleQuote && !inDoubleQuote)
                {
                    if (ch == '(') depth++;
                    else if (ch == ')')
                    {
                        depth--;
                        if (depth == 0 && i < expr.Length - 1)
                        {
                            wrapsEntireExpression = false;
                            break;
                        }
                    }
                }
            }

            if (!wrapsEntireExpression)
                break;

            expr = expr[1..^1].Trim();
        }

        return expr;
    }

    /// <summary>Finds the outermost operator at parenthesis depth 0, respecting quoted strings.</summary>
    private static int FindOperator(string expr, string op)
    {
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var depth = 0;

        for (var i = 0; i < expr.Length - op.Length + 1; i++)
        {
            var ch = expr[i];
            if (ch == '\'' && !inDoubleQuote)
                inSingleQuote = !inSingleQuote;
            else if (ch == '"' && !inSingleQuote)
                inDoubleQuote = !inDoubleQuote;
            else if (!inSingleQuote && !inDoubleQuote)
            {
                if (ch == '(') depth++;
                else if (ch == ')') depth--;
                else if (depth == 0 && string.Compare(expr, i, op, 0, op.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    return i;
            }
        }
        return -1;
    }

    private static string Unquote(string s) => s.Trim().Trim('\'', '"');

    public static IReadOnlyDictionary<string, string> BuildContext(
        string distro, string suite, string arch,
        string? upstreamDistro = null,
        string? upstreamSuite = null,
        string? upstreamArch = null,
        string? component = null) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Distro"] = distro,
            ["Suite"] = suite,
            ["Arch"] = arch,
            ["Architecture"] = arch,
            ["Component"] = component ?? string.Empty,
            ["UpstreamDistro"] = upstreamDistro ?? string.Empty,
            ["UpstreamSuite"] = upstreamSuite ?? string.Empty,
            ["UpstreamArch"] = upstreamArch ?? string.Empty,
            ["UpstreamArchitecture"] = upstreamArch ?? string.Empty,
        };
}
