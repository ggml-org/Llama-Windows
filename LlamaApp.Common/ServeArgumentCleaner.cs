using System.Text;

namespace LlamaApp.Common;

/// <summary>Lossless edits to custom serve arguments during settings migrations.</summary>
internal static class ServeArgumentCleaner
{
    /// <summary>
    /// Remove all occurrences of one option (including aliases), returning the last
    /// match or null if absent. Switches have no value; valued options accept both
    /// --name value and --name=value. Never re-quote the arguments that remain.
    /// </summary>
    internal static (string Arguments, string Flag, string? Value)? Extract(
        string? text, ReadOnlySpan<string> names, bool takesValue)
    {
        if (string.IsNullOrEmpty(text) || names.IsEmpty) return null;

        var ranges = new List<Range>();
        var tokens = ArgumentTokenizer.Tokenize(text, ranges);
        StringBuilder? remaining = null;
        string lastFlag = "";
        string? lastValue = null;
        int offset = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            int equals = takesValue ? token.IndexOf('=') : -1;
            var name = equals < 0 ? token.AsSpan() : token.AsSpan(0, equals);
            if (Match(name, names) is not { } flag)
            {
                if (TakesText(token)) i++; // its operand is never a separate option
                continue;
            }

            int start = ranges[i].Start.Value;
            lastFlag = flag;
            if (takesValue)
            {
                if (equals >= 0)
                    lastValue = token[(equals + 1)..];
                else
                {
                    if (i + 1 == tokens.Count || (LooksLikeFlag(tokens[i + 1]) && !TakesText(token)))
                        throw new FormatException($"Missing value for {token}.");
                    lastValue = tokens[++i];
                }
            }

            remaining ??= new(text.Length);
            remaining.Append(text, offset, start - offset);
            // Drop one separator with the option. If it ended a line, keep
            // that line break unless we already kept one before the option.
            offset = i + 1 < ranges.Count ? ranges[i + 1].Start.Value : text.Length;
            var gap = text.AsSpan(ranges[i].End.Value..offset);
            if (gap.ContainsAny('\r', '\n'))
            {
                while (remaining.Length > 0 && remaining[^1] is ' ' or '\t') remaining.Length--;
                if (remaining.Length > 0 && remaining[^1] is not ('\r' or '\n'))
                    remaining.Append(gap.TrimStart(" \t"));
            }
        }

        if (remaining is null) return null;
        remaining.Append(text, offset, text.Length - offset);
        return (remaining.ToString().Trim(), lastFlag, lastValue);
    }

    private static string? Match(ReadOnlySpan<char> name, ReadOnlySpan<string> names)
    {
        foreach (var alias in names)
            if (name.SequenceEqual(alias)) return alias;
        return null;
    }

    private static bool LooksLikeFlag(string token)
        => token.Length > 1 && token[0] == '-' && (token[1] == '-' || char.IsAsciiLetter(token[1]));

    // llama.cpp consumes a text/path option's next token verbatim. An option
    // can itself be a value: the final --agent in --alias --alias --agent
    // is a switch, whereas the one in --alias --agent is a literal.
    internal static bool IsTextValue(IReadOnlyList<string> tokens, int index)
    {
        bool isValue = false;
        while (index > 0 && TakesText(tokens[--index]))
            isValue = !isValue;
        return isValue;
    }

    private static bool TakesText(string option)
    {
        // common/arg.cpp accepts underscores in long option names.
        if (option.StartsWith("--", StringComparison.Ordinal))
            option = option.Replace('_', '-');

        return option is
            "-a" or "--alias" or "--tags" or "-r" or "--reverse-prompt" or
            "--dry-sequence-breaker" or "--reasoning-budget-message" or
            "--chat-template" or "--chat-template-file" or "--grammar" or "--grammar-file" or
            "-jf" or "--json-schema-file" or "--path" or "--api-prefix" or
            "--cors-origins" or "--cors-methods" or "--cors-headers" or
            "--ui-config-file" or "--webui-config-file" or "--mcp-servers-config" or
            "--connect-code" or "--slot-save-path" or "--media-path" or
            "--log-file" or "--log-prompts-dir" or "-m" or "--model" or
            "-mm" or "--mmproj" or "--ple" or "--shard" or "-hff" or "--hf-file" or
            "--lora" or "--control-vector" or "--spec-draft-model" or "-md" or "--model-draft" or
            "-lcs" or "--lookup-cache-static" or "-lcd" or "--lookup-cache-dynamic" or
            "--tts-lang" or "--tts-voice";
    }
}
