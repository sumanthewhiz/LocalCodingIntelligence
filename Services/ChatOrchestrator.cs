using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalCodingIntelligence.Models;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.Services;

public class ChatOrchestrator : IChatOrchestrator
{
    private readonly IFoundryLocalService _foundry;
    private readonly ICodeRetrievalService _retrieval;
    private readonly IRepositoryService _repo;
    private readonly IWorkspaceEditService _edit;
    private readonly IBuildService _build;
    private readonly ITrigramIndexService _index;
    private readonly ISemanticIndexService _semantic;
    private readonly ICodeGraphService _graph;
    private readonly IChatStore _chatStore;
    private readonly ISettingsService _settings;
    private readonly ILogger<ChatOrchestrator> _logger;

    public ChatOrchestrator(
        IFoundryLocalService foundry,
        ICodeRetrievalService retrieval,
        IRepositoryService repo,
        IWorkspaceEditService edit,
        IBuildService build,
        ITrigramIndexService index,
        ISemanticIndexService semantic,
        ICodeGraphService graph,
        IChatStore chatStore,
        ISettingsService settings,
        ILogger<ChatOrchestrator> logger)
    {
        _foundry = foundry;
        _retrieval = retrieval;
        _repo = repo;
        _edit = edit;
        _build = build;
        _index = index;
        _semantic = semantic;
        _graph = graph;
        _chatStore = chatStore;
        _settings = settings;
        _logger = logger;
    }

    private const string SystemPrompt = """
You are a local coding agent operating on the user's repository, running fully on-device.
You can READ files, MODIFY files on disk, and BUILD the project to check it compiles.

To act, reply with a SINGLE fenced ```json code block containing exactly one action object.
Output only that JSON block - no prose around it.

Available actions (JSON "action" field):
- {"action":"search_code","query":"text"}            -> hybrid search: tree-sitter symbol graph (definitions) + trigram substring
- {"action":"find_definition","name":"SymbolName"}    -> jump to where a function/method/class/etc. is DEFINED
- {"action":"find_references","name":"SymbolName"}     -> list where a function/method is CALLED/used (callers)
- {"action":"list_symbols","path":"relative/file"}     -> outline: all symbols defined in a file
- {"action":"list_dir","path":"relative/dir"}         -> list a directory
- {"action":"read_file","path":"relative/file","startLine":1,"endLine":80} -> read a file (range optional)
- {"action":"apply_edit","path":"relative/file","oldString":"unique existing text","newString":"replacement"} -> change part of a file
- {"action":"write_file","path":"relative/file","content":"FULL new file content"} -> overwrite or create a whole file
- {"action":"create_file","path":"relative/file","content":"..."} -> create a new file
- {"action":"delete_file","path":"relative/file"}     -> delete a file
- {"action":"build"}                                   -> compile the repository and get any errors
- {"action":"final","answer":"your answer to the user"} -> finish

Navigation tips (a tree-sitter code graph is available):
- To find "which method/function does X", use search_code with the concept; results list DEFINITIONS
  (kind + file:line) first. Then use find_references on a candidate to see who calls it - the central
  method is usually the one called from many places. Use find_definition to read the exact method.

CRITICAL rules:
- If the user asks you to add, change, fix, refactor, implement, rename, or remove code, you MUST
  actually modify the file(s) using apply_edit / write_file / create_file. Do NOT merely describe or
  suggest the change - make it on disk. Suggestions without an edit are a failure.
- To modify an existing file, PREFER apply_edit - it keeps the rest of the file intact. Always
  read_file first and copy oldString from the file so it matches a unique span. Only use write_file
  to create a new file or when your content is the file's COMPLETE new text - never a fragment.
- After you finish editing code, run build to confirm it still compiles. If build reports errors,
  read the affected file, fix them, and build again.
- Use final only once the change is actually applied and (when you edited code) build succeeds. In
  the final answer, briefly state what you changed and the build result.
- All paths are repository-relative. Emit exactly ONE json block per reply.
""";

    public async Task<string> RunTurnAsync(
        string userMessage,
        string? activeDocumentPath,
        Action<string> onToken,
        Action<AgentStep> onStep,
        CancellationToken ct)
    {
        if (!_foundry.IsReady || _foundry.ActiveModel is null)
        {
            const string msg = "No local model is loaded. Use the Model menu to load a model first.";
            onStep(new AgentStep("error", msg));
            return msg;
        }

        var session = _chatStore.Session;
        var modelName = _foundry.ActiveModel.Alias;
        var device = _foundry.DeviceLabel;
        bool wantsEdit = IsMutationRequest(userMessage);

        onStep(new AgentStep("prompt",
            $"Received your prompt ({CountWords(userMessage)} words)." +
            (wantsEdit ? " Looks like a change request - I'll edit files and verify the build." : " Preparing local context.")));

        // Retrieve relevant code: tree-sitter code graph + hybrid lexical (trigram) + semantic (embeddings).
        var retrieval = await _retrieval.BuildContextAsync(userMessage, activeDocumentPath, ct);
        var srcParts = new List<string> { "Trigram" };
        if (_graph.HasGraph) srcParts.Insert(0, "Code graph");
        if (_semantic.IsAvailable) srcParts.Add("semantic");
        string retrievalSrc = string.Join(" + ", srcParts);
        var retrievalDetail = new StringBuilder();
        retrievalDetail.Append(retrieval.IncludedFiles.Count > 0
            ? $"{retrievalSrc} -> pulled {retrieval.IncludedFiles.Count} relevant excerpt(s): {JoinFiles(retrieval.IncludedFiles)}"
            : $"{retrievalSrc} -> no direct matches; the agent will search on demand.");
        foreach (var q in retrieval.Queries)
            retrievalDetail.Append("\n    " + q);   // show the exact keywords/expressions fired
        onStep(new AgentStep("retrieval", retrievalDetail.ToString()));

        int maxIter = _settings.Defaults.MaxAgentIterations;
        string finalAnswer = string.Empty;
        var scratch = new List<ChatMessage>();
        bool edited = false;
        int enforceCount = 0;
        bool buildVerified = false;   // a build has run since the most recent edit
        bool buildFixTried = false;
        BuildResult? buildVerdict = null;
        var callCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cachedObs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int iter = 0; iter < maxIter; iter++)
        {
            ct.ThrowIfCancellationRequested();

            onStep(new AgentStep("model-call", iter == 0
                ? $"Sent prompt + retrieved context to {modelName} ({device}). Reasoning..."
                : $"Sent the result back to {modelName} ({device}) to continue (step {iter + 1})."));

            var prompt = BuildMessages(session, retrieval.Context, userMessage, scratch);
            var raw = new StringBuilder();

            await foreach (var token in _foundry.StreamChatAsync(prompt, ct))
            {
                raw.Append(token);
                onToken(token);
            }

            var response = raw.ToString();
            var call = ParseAction(response);

            // The model wants to stop (explicit "final", or plain prose with no action).
            if (call is null || call.Action.Equals("final", StringComparison.OrdinalIgnoreCase))
            {
                // 1. A change request must actually modify code before finishing (bounded retries).
                if (wantsEdit && !edited && enforceCount < 2)
                {
                    enforceCount++;
                    onStep(new AgentStep("model-said",
                        "Model answered without changing code - instructing it to apply the edit for real."));
                    scratch.Add(new ChatMessage
                    {
                        Role = ChatRole.System,
                        Content = enforceCount == 1 ? EnforceEditPrompt : EnforceEditPromptStrong,
                        IsTransient = true,
                        TokenEstimate = ChatMessage.EstimateTokens(EnforceEditPromptStrong)
                    });
                    continue;
                }

                // 2. If code was edited but never compiled, verify it now (and offer one fix pass).
                if (edited && !buildVerified && _build.CanBuild)
                {
                    onStep(new AgentStep("tool", "Building the project to check it compiles..."));
                    buildVerdict = await _build.BuildAsync(ct);
                    buildVerified = true;
                    onStep(new AgentStep("observation", Truncate(buildVerdict.Summary, 500)));

                    if (!buildVerdict.Success && !buildFixTried)
                    {
                        buildFixTried = true;
                        buildVerified = false;
                        onStep(new AgentStep("model-said", "Build failed - asking the model to fix the errors."));
                        scratch.Add(new ChatMessage
                        {
                            Role = ChatRole.System,
                            Content = "Your change does NOT compile. Fix these build errors by editing the " +
                                "file(s) with apply_edit/write_file, then reply:\n" + buildVerdict.Summary,
                            IsTransient = true,
                            TokenEstimate = ChatMessage.EstimateTokens(buildVerdict.Summary)
                        });
                        continue;
                    }
                }

                // 3. Compose the answer - honestly. Never claim a change that did not happen.
                if (wantsEdit && !edited)
                {
                    onStep(new AgentStep("final", "No change was applied."));
                    finalAnswer =
                        "I could not apply that change automatically with the current model, so the files on " +
                        "disk are unchanged. Please try again, or switch to a stronger local model such as " +
                        "qwen2.5-coder-7b (Model menu) for reliable code edits.";
                }
                else
                {
                    onStep(new AgentStep("model-said",
                        call is null ? "Model replied directly." : "Model chose to answer."));
                    finalAnswer = call?.Answer ?? response.Trim();
                    if (edited && buildVerdict is not null)
                        finalAnswer = finalAnswer.TrimEnd() + "\n\nBuild check: " +
                            (buildVerdict.Success ? "compiles cleanly (0 errors)." : "FAILED.\n" + buildVerdict.Summary);
                    onStep(new AgentStep("final",
                        edited
                            ? (buildVerdict?.Success == true ? "Change applied and verified to compile." : "Change applied.")
                            : "Composed the final answer."));
                }
                break;
            }

            // Detect a model stuck repeating the same tool call (a common weak-model loop).
            var sig = SignatureOf(call);
            int prior = callCounts.GetValueOrDefault(sig);
            callCounts[sig] = prior + 1;

            // Third time it asks for the exact same thing -> stop looping and answer from context.
            if (callCounts[sig] >= 3)
            {
                onStep(new AgentStep("model-said",
                    "Model kept repeating the same step - wrapping up with the information already gathered."));
                onStep(new AgentStep("final", "Broke a repeating tool loop; composing an answer."));
                finalAnswer = await ForceFinalAnswerAsync(session, retrieval.Context, userMessage, scratch, onToken, ct);
                break;
            }

            onStep(new AgentStep("model-said", $"Model requested the '{call.Action}' tool."));
            onStep(new AgentStep("tool", DescribeAction(call)));

            string observation;
            bool mutated = false;
            if (prior >= 1 && cachedObs.TryGetValue(sig, out var cachedResult))
            {
                // Exact repeat: don't re-run it; return the same result with a firm nudge to finish.
                observation = cachedResult +
                    "\n\n[NOTE: This is identical to your previous call and returned the same result. " +
                    "Do NOT run it again. Use the information you already have and reply now with a single " +
                    "{\"action\":\"final\",\"answer\":\"...\"} JSON block.]";
                onStep(new AgentStep("observation", "(repeat suppressed) reminding the model to finish."));
            }
            else
            {
                (observation, mutated) = await ExecuteToolAsync(call, ct);
                cachedObs[sig] = observation;
                if (mutated) { edited = true; buildVerified = false; buildVerdict = null; }
                if (call.Action.Equals("build", StringComparison.OrdinalIgnoreCase))
                {
                    buildVerified = true;
                    buildVerdict = new BuildResult(
                        observation.StartsWith("Build succeeded", StringComparison.OrdinalIgnoreCase), observation);
                }
                onStep(new AgentStep("observation", SummariseObservation(call.Action, observation)));
            }

            scratch.Add(new ChatMessage
            {
                Role = ChatRole.Assistant,
                Content = response,
                IsTransient = true,
                TokenEstimate = ChatMessage.EstimateTokens(response)
            });
            scratch.Add(new ChatMessage
            {
                Role = ChatRole.Tool,
                Content = $"Observation ({call.Action}):\n{observation}",
                IsTransient = true,
                TokenEstimate = ChatMessage.EstimateTokens(observation)
            });

            if (iter == maxIter - 1)
            {
                onStep(new AgentStep("final", "Reached the step limit; composing an answer."));
                finalAnswer = (wantsEdit && !edited)
                    ? "I hit the step limit without being able to apply the change, so the files are unchanged. " +
                      "Please try again or rephrase the request."
                    : await ForceFinalAnswerAsync(session, retrieval.Context, userMessage, scratch, onToken, ct);
            }
        }

        return string.IsNullOrWhiteSpace(finalAnswer)
            ? "(no answer produced)"
            : finalAnswer;
    }

    private static int CountWords(string s) =>
        s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>Stable signature for a tool call, used to detect exact repeats.</summary>
    private static string SignatureOf(ToolCall c)
    {
        string old = c.OldString is null ? "" : c.OldString.Length <= 40 ? c.OldString : c.OldString[..40];
        return string.Join('|', c.Action.ToLowerInvariant(), c.Path, c.Query,
            c.StartLine?.ToString() ?? "", c.EndLine?.ToString() ?? "", old);
    }

    /// <summary>
    /// Forces the model to answer from what it has already gathered, with no further tools.
    /// Used to break repeating tool loops and when the step limit is hit.
    /// </summary>
    private async Task<string> ForceFinalAnswerAsync(ChatSession session, string rag, string userMessage,
        List<ChatMessage> scratch, Action<string> onToken, CancellationToken ct)
    {
        var messages = BuildMessages(session, rag, userMessage, scratch);
        messages.Add(new ChatMessage
        {
            Role = ChatRole.System,
            Content = "You now have enough information from the steps above. Answer the user's question " +
                      "DIRECTLY in plain prose. Do NOT call any tool. Do NOT output JSON or a code block."
        });

        var sb = new StringBuilder();
        try
        {
            await foreach (var token in _foundry.StreamChatAsync(messages, ct))
            {
                sb.Append(token);
                onToken(token);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _logger.LogWarning(ex, "Forced final answer failed."); }

        var text = StripJsonFences(sb.ToString()).Trim();
        return string.IsNullOrWhiteSpace(text)
            ? "I gathered some context but couldn't compose a concise answer. Please rephrase or ask about a specific file."
            : text;
    }

    private static string StripJsonFences(string s)
    {
        // If the model still emitted a json action, surface its "answer" field or drop the block.
        var m = JsonBlockRegex.Match(s);
        if (m.Success)
        {
            try
            {
                var call = JsonSerializer.Deserialize<ToolCall>(m.Groups[1].Value, ToolCall.JsonOptions);
                if (!string.IsNullOrWhiteSpace(call?.Answer)) return call!.Answer!;
            }
            catch { }
            return s.Replace(m.Value, "").Trim();
        }
        return s;
    }

    private static string JoinFiles(IReadOnlyList<string> files)
    {
        var shown = files.Take(5).ToList();
        var more = files.Count - shown.Count;
        return string.Join(", ", shown) + (more > 0 ? $" (+{more} more)" : string.Empty);
    }

    private static string SummariseObservation(string action, string observation)
    {
        var trimmed = observation.Trim();
        return action.ToLowerInvariant() switch
        {
            "search_code" => "Index results:\n" + Truncate(trimmed, 400),
            "find_definition" => "Definition:\n" + Truncate(trimmed, 400),
            "find_references" => "References:\n" + Truncate(trimmed, 400),
            "list_symbols" => "Outline:\n" + Truncate(trimmed, 400),
            "read_file" => $"Read {observation.Split('\n').Length} line(s) from file.",
            "list_dir" => "Directory listing:\n" + Truncate(trimmed, 200),
            "build" => Truncate(trimmed, 500),
            _ => "Result: " + Truncate(trimmed, 200)
        };
    }

    private const string EnforceEditPrompt =
        "You have NOT modified any files yet, but the user asked you to change the code. " +
        "Do not just describe the change. Use read_file to inspect the exact text, then use " +
        "apply_edit (or write_file) to make the ACTUAL change on disk now. After editing, use the " +
        "build action to verify it compiles. Reply with a single json action.";

    private const string EnforceEditPromptStrong =
        "You STILL have not changed any file. Stop explaining. If apply_edit keeps failing, use " +
        "write_file and output the ENTIRE file content - the namespace, the class declaration, ALL " +
        "existing members, PLUS your addition - as one complete file. Reply with a single write_file " +
        "json action now.";

    private static readonly Regex MutationRegex = new(
        @"\b(add|create|implement|re-?implement|refactor|rename|change|modif(y|ies)|update|replace|remove|delete|fix|insert|append|introduce|extract|convert|migrate|rewrite)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsMutationRequest(string s) => MutationRegex.IsMatch(s);

    private List<ChatMessage> BuildMessages(ChatSession session, string rag, string userMessage,
        List<ChatMessage> scratch)
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = ChatRole.System, Content = SystemPrompt }
        };

        if (!string.IsNullOrWhiteSpace(session.RollingSummary))
            messages.Add(new ChatMessage
            {
                Role = ChatRole.System,
                Content = "Conversation summary so far:\n" + session.RollingSummary
            });

        // Recent verbatim turns (last 8 persisted messages).
        foreach (var m in session.Messages.Where(m => !m.IsTransient).TakeLast(8))
            messages.Add(m);

        if (!string.IsNullOrWhiteSpace(rag))
            messages.Add(new ChatMessage { Role = ChatRole.System, Content = rag });

        messages.Add(new ChatMessage { Role = ChatRole.User, Content = userMessage });
        messages.AddRange(scratch);
        return messages;
    }

    private static readonly Regex JsonBlockRegex =
        new(@"```(?:json)?\s*(\{.*?\})\s*```", RegexOptions.Singleline | RegexOptions.Compiled);

    private ToolCall? ParseAction(string response)
    {
        string? json = null;
        var m = JsonBlockRegex.Match(response);
        if (m.Success)
        {
            json = m.Groups[1].Value;
        }
        else
        {
            // Try a bare JSON object containing "action".
            int start = response.IndexOf('{');
            int end = response.LastIndexOf('}');
            if (start >= 0 && end > start)
            {
                var candidate = response.Substring(start, end - start + 1);
                if (candidate.Contains("\"action\""))
                    json = candidate;
            }
        }

        if (json is null) return null;
        try
        {
            var call = JsonSerializer.Deserialize<ToolCall>(json, ToolCall.JsonOptions);
            return string.IsNullOrWhiteSpace(call?.Action) ? null : call;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse action JSON.");
            return null;
        }
    }

    private static string DescribeAction(ToolCall c) => c.Action.ToLowerInvariant() switch
    {
        "search_code" => $"Searching for \"{c.Query}\"...",
        "find_definition" => $"Finding definition of {c.Name}...",
        "find_references" => $"Finding references to {c.Name}...",
        "list_symbols" => $"Outlining symbols in {c.Path}...",
        "list_dir" => $"Listing {c.Path}...",
        "read_file" => $"Reading {c.Path}...",
        "write_file" => $"Writing {c.Path}...",
        "create_file" => $"Creating {c.Path}...",
        "apply_edit" => $"Editing {c.Path}...",
        "delete_file" => $"Deleting {c.Path}...",
        "build" => "Building the project to check it compiles...",
        _ => $"Running {c.Action}..."
    };

    private async Task<(string Message, bool Mutated)> ExecuteToolAsync(ToolCall call, CancellationToken ct)
    {
        try
        {
            switch (call.Action.ToLowerInvariant())
            {
                case "search_code":
                    return (await SearchCodeAsync(call.Query ?? call.Name ?? string.Empty, ct), false);
                case "find_definition":
                    return (FindDefinition(call.Name ?? call.Query ?? string.Empty), false);
                case "find_references":
                    return (FindReferences(call.Name ?? call.Query ?? string.Empty), false);
                case "list_symbols":
                    return (ListSymbols(call.Path ?? string.Empty), false);
                case "list_dir":
                    return (ListDir(call.Path ?? "."), false);
                case "read_file":
                    return (ReadFile(call.Path ?? string.Empty, call.StartLine, call.EndLine), false);
                case "write_file":
                {
                    var r = await _edit.WriteFileAsync(call.Path ?? "", call.Content ?? "");
                    return (r.Message, r.Success);
                }
                case "create_file":
                {
                    var r = await _edit.CreateFileAsync(call.Path ?? "", call.Content ?? "");
                    return (r.Message, r.Success);
                }
                case "apply_edit":
                {
                    var r = await _edit.ApplyEditAsync(call.Path ?? "", call.OldString ?? "", call.NewString ?? "");
                    return (r.Message, r.Success);
                }
                case "delete_file":
                {
                    var r = await _edit.DeleteFileAsync(call.Path ?? "");
                    return (r.Message, r.Success);
                }
                case "build":
                    return ((await _build.BuildAsync(ct)).Summary, false);
                default:
                    return ($"Unknown action: {call.Action}", false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tool execution failed: {Action}", call.Action);
            return ($"Error executing {call.Action}: {ex.Message}", false);
        }
    }

    /// <summary>
    /// Hybrid search: the tree-sitter symbol graph (definitions, ranked, kind + file:line) first,
    /// then fused lexical (trigram) + semantic (embeddings) text matches, so the model can jump
    /// straight to the method/class that matches a concept instead of guessing from raw substrings.
    /// </summary>
    private async Task<string> SearchCodeAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Empty query.";

        var header = new StringBuilder();
        var terms = QueryTerms(query);
        header.AppendLine($"query: \"{query}\"");
        header.AppendLine($"terms fired [OR/union across terms; each term = trigram substring; the full "
            + $"phrase is tried first; semantic uses the whole-query embedding]: [{string.Join(", ", terms)}]");

        // 1. Symbol graph: definitions whose name matches the query concept.
        int symCount = 0;
        if (_graph.HasGraph)
        {
            var gsyms = _graph.SearchSymbols(query, SymbolKindGroup.All, 12);
            symCount = gsyms.Count;
            if (gsyms.Count > 0)
            {
                header.AppendLine("Symbols (tree-sitter code graph):");
                foreach (var gh in gsyms)
                {
                    var gs = gh.Symbol;
                    int callers = _graph.ReferencingFiles(gs.Name).Count;
                    var gtag = gs.IsDefinition ? "def" : "decl";
                    header.AppendLine($"  [{gs.Kind}/{gtag}] {gs.Qualified}  {_repo.ToRepoRelative(gs.FilePath)}:{gs.StartLine}"
                        + (callers > 0 ? $"  (called from {callers} file(s))" : ""));
                }
            }
        }

        // 2. Text matches: fuse lexical (trigram) + semantic (embeddings) via Reciprocal Rank Fusion.
        int rrfK = Math.Max(1, _settings.Defaults.RrfK);

        // Lexical (trigram) ranking.
        var lex = _index.Search(query, 15);

        // Semantic ranking (whole-query embedding), when a model is available.
        IReadOnlyList<Models.SearchHit> sem = Array.Empty<Models.SearchHit>();
        if (_semantic.IsAvailable)
        {
            try { sem = await _semantic.SearchAsync(query, _settings.Defaults.SemanticTopK, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Semantic search_code failed; lexical only."); }
        }

        // Reciprocal Rank Fusion keyed by file:line, tracking which retriever(s) surfaced each.
        var score = new Dictionary<string, double>();
        var best = new Dictionary<string, Models.SearchHit>();
        var src = new Dictionary<string, string>();

        void Fuse(IReadOnlyList<Models.SearchHit> ranked, string tag)
        {
            for (int i = 0; i < ranked.Count; i++)
            {
                var h = ranked[i];
                var key = $"{h.FilePath}:{h.Line}";
                score[key] = (score.TryGetValue(key, out var s) ? s : 0) + 1.0 / (rrfK + i);
                if (!best.ContainsKey(key)) best[key] = h;
                src[key] = src.TryGetValue(key, out var t) && t != tag ? "both" : tag;
            }
        }
        Fuse(lex, "lex");
        Fuse(sem, "sem");

        var sb = new StringBuilder();
        if (score.Count > 0)
        {
            sb.AppendLine(sem.Count > 0 ? "Text matches (hybrid: trigram + semantic):" : "Text matches (trigram):");
            int shown = 0;
            foreach (var kv in score.OrderByDescending(k => k.Value))
            {
                var h = best[kv.Key];
                // Skip low-signal config/metadata files (e.g. .gitignore) unless the query names one.
                if (IsLowSignalFile(h.FilePath) &&
                    !query.Contains(Path.GetFileName(h.FilePath), StringComparison.OrdinalIgnoreCase))
                    continue;
                sb.AppendLine($"  [{src[kv.Key]}] {_repo.ToRepoRelative(h.FilePath)}:{h.Line}: {Truncate(h.Snippet, 160)}");
                if (++shown >= 15) break;
            }
        }

        var result = (header.ToString() + sb.ToString()).TrimEnd();
        return string.IsNullOrEmpty(result) ? "No matches found." : result;
    }

    private static readonly HashSet<string> LowSignalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", ".gitattributes", ".gitmodules", ".editorconfig", ".gitkeep",
        ".dockerignore", ".npmignore", ".prettierignore", "license", "license.txt",
        "license.md", "copying", "notice", ".ds_store", "thumbs.db"
    };

    private static bool IsLowSignalFile(string path)
    {
        if (LowSignalNames.Contains(Path.GetFileName(path))) return true;
        return Path.GetExtension(path).Equals(".lock", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex TermSplit = new(@"[^A-Za-z0-9_\-]+", RegexOptions.Compiled);
    private static readonly HashSet<string> TermStop = new(StringComparer.OrdinalIgnoreCase)
    { "or","and","not","the","a","an","of","to","is","are","in","on","for","with" };

    /// <summary>Split a query into searchable terms: the whole query, plus meaningful tokens.</summary>
    private static IReadOnlyList<string> QueryTerms(string query)
    {
        var terms = new List<string>();
        var q = query.Trim();
        if (q.Length >= 3) terms.Add(q);                     // try the whole phrase first
        foreach (var t in TermSplit.Split(q))
            if (t.Length >= 3 && !TermStop.Contains(t)) terms.Add(t);
        return terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private string FindDefinition(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Provide a symbol name.";
        var defs = _graph.DefinitionsOf(name);
        if (defs.Count == 0) return $"No definition found for '{name}'. Try search_code instead.";
        var sb = new StringBuilder();
        foreach (var d in defs.Take(10))
            sb.AppendLine($"[{d.Kind}/{(d.IsDefinition ? "def" : "decl")}] {d.Qualified}  "
                + $"{_repo.ToRepoRelative(d.FilePath)}:{d.StartLine}-{d.EndLine}  {Truncate(d.Signature, 120)}");
        return sb.ToString();
    }

    private string FindReferences(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Provide a symbol name.";
        var refs = _graph.ReferencesTo(name, 40);
        if (refs.Count == 0) return $"No call sites found for '{name}'.";
        var files = _graph.ReferencingFiles(name);
        var sb = new StringBuilder();
        sb.AppendLine($"'{name}' is called from {files.Count} file(s):");
        foreach (var r in refs.Take(20))
            sb.AppendLine($"  {_repo.ToRepoRelative(r.FilePath)}:{r.Line}"
                + (string.IsNullOrEmpty(r.CallerQualified) ? "" : $"  in {r.CallerQualified}"));
        return sb.ToString();
    }

    private string ListSymbols(string path)
    {
        var abs = _repo.ToAbsolute(path);
        if (!_repo.IsWithinRepo(abs)) return "Path outside repository.";
        var syms = _graph.SymbolsInFile(abs);
        if (syms.Count == 0) return "No symbols (file not parsed or unsupported language).";
        var sb = new StringBuilder();
        foreach (var s in syms)
            sb.AppendLine($"  {s.StartLine,5}  [{s.Kind}] {s.Qualified}");
        return sb.ToString();
    }

    private string ListDir(string path)
    {
        var abs = _repo.ToAbsolute(path);
        if (!_repo.IsWithinRepo(abs)) return "Path outside repository.";
        if (!Directory.Exists(abs)) return "Directory not found.";
        var children = _repo.GetChildren(abs);
        var sb = new StringBuilder();
        foreach (var c in children)
            sb.AppendLine((c.IsDirectory ? "[dir]  " : "[file] ") + c.Name);
        return sb.Length == 0 ? "(empty)" : sb.ToString();
    }

    private string ReadFile(string path, int? startLine, int? endLine)
    {
        var abs = _repo.ToAbsolute(path);
        if (!_repo.IsWithinRepo(abs)) return "Path outside repository.";
        if (!File.Exists(abs)) return "File not found.";
        try
        {
            var lines = File.ReadAllLines(abs);
            int total = lines.Length;

            // Small/medium files: return the WHOLE file, raw (so the model has full context and can
            // copy an exact oldString for apply_edit). Avoids tiny reads that trigger re-read loops.
            if (total <= 400)
                return total == 0 ? "(empty file)" : string.Join("\n", lines) + "\n";

            // Large file: honor the requested range but guarantee a useful minimum window, and tell
            // the model the total size + which slice it got so it doesn't blindly re-read the same part.
            int start = Math.Max(1, startLine ?? 1);
            int end = endLine.HasValue ? Math.Min(total, Math.Max(endLine.Value, start)) : Math.Min(total, start + 200);
            if (end - start < 80) end = Math.Min(total, start + 80); // minimum useful window
            if (end - start > 400) end = start + 400;                // cap
            var sb = new StringBuilder();
            sb.AppendLine($"// {_repo.ToRepoRelative(abs)} - lines {start}-{end} of {total}");
            for (int i = start; i <= end; i++)
                sb.AppendLine(lines[i - 1]);
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error reading file: {ex.Message}";
        }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
