using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SanqiuTingji;

/// Zero-daemon stdio JSON-RPC 2.0 MCP server (`sanqiu-mcp`) for external AI clients.
/// Provides read-only search/detail access to local meetings, notes, memos, and glossary, plus
/// proposal-only glossary update suggestions written to `glossary-proposals.json` for user review.
/// Never reads API keys or directly mutates `glossary.json` / meeting records.
public sealed class McpServer
{
    public const string ProtocolVersion = "2024-11-05";
    public const string ServerName = "sanqiu-tingji-mcp";
    public const string ServerVersion = "1.0.0";
    private const int MaxSearchLimit = 50;
    private const int MaxTranscriptLimit = 150;
    private const int MaxProposalItems = 30;
    private const int MaxTermChars = 48;

    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    private readonly string dataRoot;

    public McpServer(string? dataRoot = null)
    {
        this.dataRoot = string.IsNullOrWhiteSpace(dataRoot) ? Paths.Roaming : Path.GetFullPath(dataRoot.Trim());
    }

    /// Runs the line-delimited JSON-RPC 2.0 stdio loop until EOF.
    public void Run(TextReader input, TextWriter output)
    {
        string? line;
        while ((line = input.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = HandleJsonLine(line);
            if (response != null)
            {
                output.WriteLine(response);
                output.Flush();
            }
        }
    }

    /// Handles one JSON-RPC 2.0 request line. Returns null for notifications (requests without `id`).
    public string? HandleJsonLine(string line)
    {
        JsonObject? req;
        try
        {
            req = JsonNode.Parse(line) as JsonObject;
        }
        catch (Exception e)
        {
            return ErrorResponse(null, -32700, $"Invalid JSON: {e.Message}");
        }
        if (req == null) return ErrorResponse(null, -32600, "Request must be a JSON object.");

        var hasId = req.TryGetPropertyValue("id", out var idNode);
        var method = req["method"]?.GetValue<string>() ?? "";
        var @params = req["params"] as JsonObject;

        // Notifications carry no `id` and expect no reply.
        if (!hasId || idNode == null) return null;

        try
        {
            return method switch
            {
                "initialize" => OkResponse(idNode, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = ServerName,
                        ["version"] = ServerVersion,
                    },
                }),
                "ping" => OkResponse(idNode, new JsonObject()),
                "tools/list" => OkResponse(idNode, ToolDefinitions()),
                "tools/call" => HandleToolCall(idNode, @params),
                _ => ErrorResponse(idNode, -32601, $"Unknown method: {method}"),
            };
        }
        catch (Exception e)
        {
            return ErrorResponse(idNode, -32603, e.Message);
        }
    }

    private string HandleToolCall(JsonNode idNode, JsonObject? @params)
    {
        var name = @params?["name"]?.GetValue<string>() ?? "";
        var args = @params?["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            JsonNode payload = name switch
            {
                "search_meetings" => RunSearchMeetings(args),
                "get_meeting_detail" => RunGetMeetingDetail(args),
                "get_glossary_and_corrections" => RunGetGlossaryAndCorrections(args),
                "propose_glossary_updates" => RunProposeGlossaryUpdates(args),
                _ => throw new InvalidOperationException($"Unknown tool: {name}"),
            };
            return OkResponse(idNode, new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = payload.ToJsonString(WireJson),
                    },
                },
                ["isError"] = false,
            });
        }
        catch (Exception e)
        {
            return OkResponse(idNode, new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = e.Message,
                    },
                },
                ["isError"] = true,
            });
        }
    }

    private JsonObject RunSearchMeetings(JsonObject args)
    {
        var query = (args["query"]?.GetValue<string>() ?? "").Trim();
        var groupQuery = (args["group"]?.GetValue<string>() ?? "").Trim();
        var days = Math.Clamp(args["days"]?.GetValue<int>() ?? 0, 0, 3650);
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 20, 1, MaxSearchLimit);
        var includeArchived = args["include_archived"]?.GetValue<bool>() ?? false;

        var store = new SessionStore(Path.Combine(dataRoot, "Sessions"));
        var groupNames = store.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.OrdinalIgnoreCase);
        DateTime? cutoffUtc = days > 0 ? DateTime.UtcNow.AddDays(-days) : null;

        var matched = new JsonArray();
        var totalMatched = 0;

        foreach (var s in store.All)
        {
            if (!includeArchived && store.IsArchived(s.Id)) continue;
            if (cutoffUtc is { } cut && s.StartedAt.ToUniversalTime() < cut) continue;

            var gid = store.GroupOf(s.Id);
            var gName = gid != null && groupNames.TryGetValue(gid, out var gn) ? gn : "";
            if (groupQuery.Length > 0 && !gName.Contains(groupQuery, StringComparison.OrdinalIgnoreCase)) continue;
            if (query.Length > 0 && !SessionSearch.Matches(s, query)) continue;

            totalMatched++;
            if (matched.Count >= limit) continue;

            var entry = new JsonObject
            {
                ["id"] = s.Id,
                ["title"] = s.DisplayTitle,
                ["startedAt"] = s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                ["durationSeconds"] = (int)Math.Round(s.Duration.TotalSeconds),
                ["group"] = gName,
                ["lineCount"] = s.Lines.Count,
                ["memoCount"] = s.UserNotes?.Count ?? 0,
                ["hasNotes"] = s.Notes != null,
                ["summary"] = Truncate(s.Notes?.Summary ?? "", 220),
            };
            if (query.Length > 0)
            {
                var snippets = CollectSnippets(s, query, maxSnippets: 3);
                if (snippets.Count > 0) entry["snippets"] = snippets;
            }
            matched.Add(entry);
        }

        return new JsonObject
        {
            ["query"] = query,
            ["totalMatched"] = totalMatched,
            ["returned"] = matched.Count,
            ["meetings"] = matched,
        };
    }

    private JsonObject RunGetMeetingDetail(JsonObject args)
    {
        var sessionId = (args["session_id"]?.GetValue<string>() ?? "").Trim();
        if (sessionId.Length == 0) throw new ArgumentException("缺少 session_id。");

        var includeTranscript = args["include_transcript"]?.GetValue<bool>() ?? true;
        var offset = Math.Max(0, args["transcript_offset"]?.GetValue<int>() ?? 0);
        var limit = Math.Clamp(args["transcript_limit"]?.GetValue<int>() ?? 80, 1, MaxTranscriptLimit);

        var store = new SessionStore(Path.Combine(dataRoot, "Sessions"));
        var s = store.Snapshot(sessionId) ?? throw new InvalidOperationException($"未找到会议：{sessionId}");

        var names = SpeakerLabels.Names(s);
        var numbers = SpeakerLabels.Numbers(s.Lines);
        var result = new JsonObject
        {
            ["id"] = s.Id,
            ["title"] = s.DisplayTitle,
            ["startedAt"] = s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            ["durationSeconds"] = (int)Math.Round(s.Duration.TotalSeconds),
            ["totalLines"] = s.Lines.Count,
        };

        if (s.Notes is { } rawNotes)
        {
            var notes = SpeakerLabels.WithNames(rawNotes, names);
            var topics = new JsonArray();
            foreach (var t in notes.Topics)
            {
                var pts = new JsonArray();
                foreach (var p in t.Points) pts.Add(p);
                topics.Add(new JsonObject
                {
                    ["title"] = t.Title,
                    ["summary"] = t.Summary,
                    ["points"] = pts,
                });
            }
            var conclusions = new JsonArray();
            foreach (var c in notes.Conclusions)
                conclusions.Add(new JsonObject { ["text"] = c.Text, ["owner"] = c.Owner ?? "", ["due"] = c.Due ?? "" });
            var todos = new JsonArray();
            foreach (var td in notes.Todos)
                todos.Add(new JsonObject { ["text"] = td.Text, ["owner"] = td.Owner ?? "", ["due"] = td.Due ?? "" });

            result["notes"] = new JsonObject
            {
                ["summary"] = notes.Summary,
                ["topics"] = topics,
                ["conclusions"] = conclusions,
                ["todos"] = todos,
            };
        }

        if (s.UserNotes is { Count: > 0 } memos)
        {
            var memoArr = new JsonArray();
            foreach (var m in memos)
            {
                memoArr.Add(new JsonObject
                {
                    ["time"] = m.T is { } t ? TranscriptExport.Clock(t) : "",
                    ["text"] = m.Text,
                });
            }
            result["userNotes"] = memoArr;
        }

        if (includeTranscript)
        {
            var linesArr = new JsonArray();
            var slice = s.Lines.Skip(offset).Take(limit);
            foreach (var l in slice)
            {
                var speaker = l.Speaker == "me"
                    ? "我"
                    : numbers.TryGetValue(l.Id, out var num)
                        ? SpeakerLabels.Label(num, names)
                        : "对方";
                var row = new JsonObject
                {
                    ["id"] = l.Id,
                    ["time"] = TranscriptExport.Clock(l.T),
                    ["speaker"] = speaker,
                    ["text"] = l.Src,
                };
                if (!string.IsNullOrEmpty(l.RawSrc) && l.RawSrc != l.Src)
                    row["rawText"] = l.RawSrc;
                linesArr.Add(row);
            }
            result["transcriptOffset"] = offset;
            result["transcriptReturned"] = linesArr.Count;
            result["transcript"] = linesArr;
        }

        return result;
    }

    private JsonObject RunGetGlossaryAndCorrections(JsonObject args)
    {
        var includeCandidates = args["include_candidates"]?.GetValue<bool>() ?? true;
        var glossary = new Glossary(Path.Combine(dataRoot, "glossary.json"));

        var termsArr = new JsonArray();
        foreach (var t in glossary.Terms)
        {
            var mis = new JsonArray();
            foreach (var m in t.Misheard) mis.Add(m);
            termsArr.Add(new JsonObject
            {
                ["text"] = t.Text,
                ["misheard"] = mis,
                ["group"] = t.Group,
                ["note"] = t.Note,
                ["enabled"] = t.Enabled,
            });
        }

        var result = new JsonObject
        {
            ["termCount"] = termsArr.Count,
            ["terms"] = termsArr,
        };

        if (includeCandidates)
        {
            var learning = new GlossaryLearning(
                Path.Combine(dataRoot, "glossary-candidates.json"),
                Path.Combine(dataRoot, "glossary-proposals.json"));
            var candArr = new JsonArray();
            foreach (var c in learning.AllActiveCandidates().Take(50))
            {
                candArr.Add(new JsonObject
                {
                    ["before"] = c.Before,
                    ["after"] = c.After,
                    ["source"] = c.Source,
                    ["evidenceCount"] = c.EvidenceCount,
                    ["note"] = c.Note,
                });
            }
            result["candidates"] = candArr;
        }

        return result;
    }

    private JsonObject RunProposeGlossaryUpdates(JsonObject args)
    {
        var summary = (args["summary"]?.GetValue<string>() ?? "").Trim();
        if (summary.Length == 0) throw new ArgumentException("缺少 summary（请用一句话说明本次词库建议依据）。");
        if (summary.Length > 240) summary = summary[..240];

        if (args["items"] is not JsonArray rawItems || rawItems.Count == 0)
            throw new ArgumentException("缺少 items（至少包含 1 条词条建议）。");

        var accepted = new List<GlossaryProposalItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var node in rawItems)
        {
            if (accepted.Count >= MaxProposalItems) break;
            if (node is not JsonObject obj) continue;
            var after = (obj["after"]?.GetValue<string>() ?? "").Trim();
            var before = (obj["before"]?.GetValue<string>() ?? "").Trim();
            var note = (obj["note"]?.GetValue<string>() ?? "").Trim();
            var group = (obj["group"]?.GetValue<string>() ?? "").Trim();
            if (after.Length == 0 || after.Length > MaxTermChars || before.Length > MaxTermChars || before == after) continue;
            if (!seen.Add($"{before}\u0000{after}")) continue;
            accepted.Add(new GlossaryProposalItem
            {
                Before = before,
                After = after,
                Note = note.Length > 160 ? note[..160] : note,
                Group = group.Length > 32 ? group[..32] : group,
            });
        }

        if (accepted.Count == 0)
            throw new ArgumentException("没有有效的词条建议（after 不能为空、长度不超过 48 字且不能与 before 相同）。");

        var batch = new GlossaryProposalBatch
        {
            Source = "mcp",
            Summary = summary,
            CreatedAtUtc = DateTime.UtcNow,
            Items = accepted,
        };
        var proposalsFile = Path.Combine(dataRoot, "glossary-proposals.json");
        GlossaryLearning.AppendProposalBatch(proposalsFile, batch);

        return new JsonObject
        {
            ["proposalId"] = batch.Id,
            ["queuedCount"] = accepted.Count,
            ["status"] = "pending_user_confirmation",
            ["message"] = "已写入词库提案文件，请在三秋听记的「词库」窗口中核对后一键加入。",
        };
    }

    private static JsonArray CollectSnippets(Session s, string query, int maxSnippets)
    {
        var arr = new JsonArray();
        if (s.UserNotes != null)
        {
            foreach (var m in s.UserNotes)
            {
                if (arr.Count >= maxSnippets) break;
                if (m.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
                    arr.Add($"[手记] {Truncate(m.Text, 120)}");
            }
        }
        foreach (var l in s.Lines)
        {
            if (arr.Count >= maxSnippets) break;
            if (l.Src.Contains(query, StringComparison.OrdinalIgnoreCase))
                arr.Add($"[{TranscriptExport.Clock(l.T)}] {Truncate(l.Src, 120)}");
        }
        return arr;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static JsonObject ToolDefinitions() => new()
    {
        ["tools"] = new JsonArray
        {
            new JsonObject
            {
                ["name"] = "search_meetings",
                ["description"] = "只读检索三秋听记本地历史会议（标题、纪要、待办、我的手记与逐字稿），按时间倒序返回匹配摘要与片段。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["query"] = new JsonObject { ["type"] = "string", ["description"] = "可选搜索关键词（留空则按时间列出近期会议）" },
                        ["group"] = new JsonObject { ["type"] = "string", ["description"] = "可选分组名过滤" },
                        ["days"] = new JsonObject { ["type"] = "integer", ["description"] = "可选近 N 天过滤（0 表示不限）" },
                        ["limit"] = new JsonObject { ["type"] = "integer", ["description"] = "最多返回条数（1～50，默认 20）" },
                        ["include_archived"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否包含已归档会议（默认 false）" },
                    },
                },
            },
            new JsonObject
            {
                ["name"] = "get_meeting_detail",
                ["description"] = "只读读取某场会议的结构化纪要（摘要、议题、结论、待办）、我的手记与分页逐字稿（含精校前原句 rawText）。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray { "session_id" },
                    ["properties"] = new JsonObject
                    {
                        ["session_id"] = new JsonObject { ["type"] = "string", ["description"] = "会议 ID（由 search_meetings 返回）" },
                        ["include_transcript"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否附带逐字稿（默认 true）" },
                        ["transcript_offset"] = new JsonObject { ["type"] = "integer", ["description"] = "逐字稿起始行号（默认 0）" },
                        ["transcript_limit"] = new JsonObject { ["type"] = "integer", ["description"] = "单次最多返回逐字稿行数（1～150，默认 80）" },
                    },
                },
            },
            new JsonObject
            {
                ["name"] = "get_glossary_and_corrections",
                ["description"] = "只读查询当前词库词条以及近期手工纠偏/AI 精校沉淀出的高频误识候选，便于发现缺失的专业术语或同音词条。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["include_candidates"] = new JsonObject { ["type"] = "boolean", ["description"] = "是否包含自动学习候选（默认 true）" },
                    },
                },
            },
            new JsonObject
            {
                ["name"] = "propose_glossary_updates",
                ["description"] = "以提案形式提交新增词条或常见误识映射建议，仅写入待确认提案队列，不直接修改用户词库；由用户在三秋听记词库窗口一键确认后生效。",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray { "summary", "items" },
                    ["properties"] = new JsonObject
                    {
                        ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "一两句话概括本次词库建议的依据" },
                        ["items"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["required"] = new JsonArray { "after" },
                                ["properties"] = new JsonObject
                                {
                                    ["before"] = new JsonObject { ["type"] = "string", ["description"] = "可选：常被误识成的写法" },
                                    ["after"] = new JsonObject { ["type"] = "string", ["description"] = "正确标准写法" },
                                    ["note"] = new JsonObject { ["type"] = "string", ["description"] = "可选：术语说明" },
                                    ["group"] = new JsonObject { ["type"] = "string", ["description"] = "可选：推荐词库分类名" },
                                },
                            },
                        },
                    },
                },
            },
        },
    };

    private static string OkResponse(JsonNode id, JsonNode result) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result,
        }.ToJsonString(WireJson);

    private static string ErrorResponse(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(WireJson);
}
