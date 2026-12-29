namespace LlamaApp.Common;

/// <summary>
/// Policy for the free-form "custom serve arguments" setting. llama.cpp honors
/// the last occurrence of a repeated flag, and the custom tokens are appended
/// after the app's own — so without this an entry like <c>--host 0.0.0.0</c>
/// would silently override the validated listen address (and the Settings UI
/// would keep claiming "Localhost"). The app owns the flags that define the
/// bind, the auth key, and the per-model preset, so those are reserved.
///
/// <para>Also provides redaction for the launch log: some llama.cpp flags take
/// a secret value, and the raw custom text is otherwise echoed verbatim into
/// <c>%LOCALAPPDATA%\Llama\logs</c>.</para>
/// </summary>
public static class ServeArgumentPolicy
{
    /// <summary>
    /// Flags the app sets itself and refuses in custom arguments. <c>--host</c>
    /// and <c>--port</c> define the reachable endpoint; <c>--api-key</c> the
    /// app-managed auth; <c>--models-preset</c> the per-model context file;
    /// <c>--models-dir</c> the "Open With" local-models folder; <c>--agent</c>
    /// (and its negation/alias) the app-managed agent-mode setting; the
    /// <c>--ssl*</c> flags change the transport (and would break the
    /// loopback client's assumptions).
    ///
    /// <para>Also the secret-bearing flags: custom arguments become process
    /// argv, where a value leaks into command-line auditing (Event Log 4688),
    /// EDR telemetry, crash dumps and process listings. The app's own
    /// channels exist precisely to keep secrets off argv — the HF token
    /// travels as the server's HF_TOKEN environment variable, the API key as
    /// <c>--api-key-file</c>, the key password as <c>--ssl-key-pass</c>'s
    /// file-based counterpart — so a custom-args copy of any of them is
    /// refused (matching <see cref="SecretFlags"/>).</para>
    /// </summary>
    public static readonly IReadOnlyList<string> ReservedFlags = new[]
    {
        "--host",
        "--port",
        "--api-key",
        "--api-key-file",
        "--models-preset",
        "--models-dir",
        "--agent",
        "--no-agent",
        "--no_agent", // llama.cpp accepts underscores in long options
        "-ag",
        "-no-ag",
        "--ssl",
        "--ssl-key-file",
        "--ssl-cert-file",
        "--hf-token",
        "--ssl-key-pass",
    };

    private static bool? AgentSwitch(string token) => token switch
    {
        "--agent" or "-ag" => true,
        "--no-agent" or "--no_agent" or "-no-ag" => false,
        _ => null,
    };

    // llama.cpp consumes a text/path option's next token verbatim, even
    // when it looks like a switch. Keep this rule specific to agent mode:
    // it must not loosen the policy for endpoint, auth or secret flags.
    private static bool IsTextValue(IReadOnlyList<string> tokens, int index)
    {
        // An option can itself be a value: --alias --alias --agent.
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

    /// <summary>
    /// Move pre-checkbox agent switches out of the custom argument list.
    /// The last switch wins. Preserve the spelling and quoting of other arguments.
    /// </summary>
    public static (string Arguments, bool Enabled)? ExtractAgentMode(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        var ranges = new List<Range>();
        var tokens = ArgumentTokenizer.Tokenize(text, ranges);
        bool enabled = false;
        System.Text.StringBuilder? remaining = null;
        int offset = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (AgentSwitch(tokens[i]) is not { } mode || IsTextValue(tokens, i)) continue;

            enabled = mode;
            remaining ??= new(text.Length);
            remaining.Append(text, offset, ranges[i].Start.Value - offset);
            // Remove one separator with the flag, keeping newlines between
            // the surviving arguments when the flag ended a line.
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
        return (remaining.ToString().Trim(), enabled);
    }

    /// <summary>Flags whose value must never be written to the log.</summary>
    public static readonly IReadOnlyList<string> SecretFlags = new[]
    {
        "--api-key",
        "--api-key-file",
        "--hf-token",
        "--ssl-key-file",
        "--ssl-key-pass",
    };

    /// <summary>
    /// Returns a user-facing error when <paramref name="tokens"/> contains a
    /// reserved flag, or null when the arguments are acceptable.
    /// </summary>
    public static string? Validate(IReadOnlyList<string> tokens)
        => FindReservedFlag(tokens) is { } flag
            ? $"{flag} is managed by Llama and can't be used in custom arguments."
            : null;

    /// <summary>The first reserved flag present, matched as <c>--flag</c> or <c>--flag=value</c> (case-insensitive).</summary>
    public static string? FindReservedFlag(IReadOnlyList<string> tokens)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            foreach (var flag in ReservedFlags)
            {
                if (!IsFlag(tokens[i], flag)) continue;
                if (AgentSwitch(flag) is not null && IsTextValue(tokens, i)) break;
                return flag;
            }
        }
        return null;
    }

    /// <summary>
    /// Renders tokens for logging with secret-flag values replaced by
    /// <c>***</c> — both the <c>--flag value</c> and <c>--flag=value</c> forms.
    /// </summary>
    public static string RedactForLog(IEnumerable<string> tokens)
    {
        var output = new List<string>();
        var redactNext = false;

        foreach (var token in tokens)
        {
            if (redactNext)
            {
                output.Add("***");
                redactNext = false;
                continue;
            }

            var secret = SecretFlags.FirstOrDefault(f => IsFlag(token, f));
            if (secret is null)
            {
                output.Add(token);
                continue;
            }

            // "--flag=value" already carries the value; "--flag value" takes
            // the next token.
            if (token.Length > secret.Length && token[secret.Length] == '=')
                output.Add($"{secret}=***");
            else
            {
                output.Add(token);
                redactNext = true;
            }
        }

        return string.Join(' ', output);
    }

    private static bool IsFlag(string token, string flag)
        => token.Equals(flag, StringComparison.OrdinalIgnoreCase)
           || (token.Length > flag.Length
               && token.StartsWith(flag, StringComparison.OrdinalIgnoreCase)
               && token[flag.Length] == '=');
}
