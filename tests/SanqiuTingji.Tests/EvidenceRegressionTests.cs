using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using SanqiuTingji;

namespace SanqiuTingji.Tests;

/// Offline adversarial model replies. No HTTP client, key store, or user meeting needed.
public sealed class EvidenceRegressionTests
{
    private static readonly DateTime Start = new(2026, 12, 4, 9, 0, 0, DateTimeKind.Local);
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static List<TranscriptLine> Lines(params string[] words) => words.Select((src, i) =>
        new TranscriptLine { Id = $"record-{i}", T = 15 + i * 23, Src = src }).ToList();
    private static string JsonText(object value) => JsonSerializer.Serialize(value, Readable);
    private static Task<MeetingNotes> Generate(List<TranscriptLine> lines, Func<string, string> reply,
        Func<string, Task<string>>? root = null) => NotesBatch.Generate(lines, "Simplified Chinese", null,
        NoteTemplates.BuiltIn[0], Start, prompt => Task.FromResult(reply(prompt)), finalChat: root);
    private static IEnumerable<NoteItem> Items(MeetingNotes notes, string key) =>
        (key == "todos" ? notes.Todos : notes.Conclusions)
        .Concat(notes.Parts().Where(part => part.Key == key).SelectMany(part => part.Items));

    [Fact]
    public async Task GenuineCitationCannotLaunderInventedClaimsOrAssignments()
    {
        var lines = Lines("今天核对还书提醒的试点记录。", "林青负责整理意见，下周提交。",
            "陈岚介绍了去年的问卷结果。", "我们决定本轮只在南馆试点。");
        var reply = JsonText(new
        {
            extracts = new object[] {
                new { id = "L2", quote = lines[1].Src, section = "todos", owner = "陈岚", due = "12月11日（周五）", text = "必须签订外包合同" },
                new { id = "L4", quote = lines[3].Src, section = "conclusions", text = "东馆同步上线" },
                new { id = "L3", quote = "甲方承担经费。", section = "conclusions" },
                new { id = "L1", quote = lines[2].Src, section = "todos" }, // Genuine words, wrong turn.
            },
            title = "采购审批会", summary = "费用由总部垫付。", terms = new[] { new { name = "保密评估", note = "强制执行" } },
            todos = new[] { new { text = "发起供应商招标", evidence = new[] { "L2" }, quote = lines[1].Src } },
        });
        var notes = await Generate(lines, _ => reply);
        var view = JsonText(notes);
        Assert.Contains(lines[1].Src, notes.Summary);
        Assert.Contains(lines[3].Src, notes.Summary);
        Assert.NotNull(notes.SourceExcerpts);
        Assert.All(notes.SourceExcerpts, e => {
            Assert.InRange(e.Line, 1, lines.Count);
            Assert.Contains(e.Text, lines[e.Line - 1].Src, StringComparison.Ordinal);
        });
        foreach (var fake in new[] { "必须签订外包合同", "东馆同步上线", "甲方承担经费", "采购审批会", "费用由总部垫付", "保密评估", "发起供应商招标", "12月11日" })
            Assert.DoesNotContain(fake, view);
        Assert.DoesNotContain(Items(notes, "todos"), i => i.Owner == "陈岚");
        // Ordinary speech need not be classed as an action or decision; it must still be visible verbatim.
        Assert.DoesNotContain(Items(notes, "todos"), i => i.Text.Contains("林青") && i.T != lines[1].T);
    }

    [Fact]
    public async Task GenuineSubstringCannotRemoveNegationAndQuestionsCannotBecomeDecisions()
    {
        var lines = Lines("北馆并未决定马上停发纸质票。", "电子票是否取代纸票还没定。",
            "能否让林青负责售票？", "决定：先保留南馆人工窗口。");
        var notes = await Generate(lines, _ => JsonText(new { extracts = new[] {
            new { id = "L1", quote = "决定马上停发纸质票。", section = "conclusions" },
            new { id = "L2", quote = lines[1].Src, section = "conclusions" },
            new { id = "L3", quote = lines[2].Src, section = "todos" },
            new { id = "L4", quote = lines[3].Src, section = "conclusions" },
        } }));
        // A neutral topic or summary must not present the cropped affirmative as a stand-alone fact either.
        var withoutWholeNegative = JsonText(notes).Replace(lines[0].Src, "", StringComparison.Ordinal);
        Assert.DoesNotContain("决定马上停发纸质票。", withoutWholeNegative);
        Assert.DoesNotContain(Items(notes, "conclusions"), i => i.Text.Contains("停发") || i.Text.Contains("电子票"));
        Assert.DoesNotContain(Items(notes, "todos"), i => i.Text.Contains("售票") || i.Owner == "林青");
        Assert.Contains(Items(notes, "conclusions"), i => i.Text.Contains("南馆人工窗口") && i.T == lines[3].T);
    }

    [Fact]
    public async Task MatchingWordsElsewhereDoNotProveWhoOwnsWhichTaskOrDeadline()
    {
        var lines = Lines("待办：吴越负责打印入馆证，周三下班前交付。", "待办：罗宁负责更新地图，下周提交。",
            "志愿者的排班还没人接手，日期也没定。");
        var notes = await Generate(lines, _ => JsonText(new { extracts = new[] {
            new { id = "L1", quote = lines[0].Src, section = "todos", owner = "罗宁", due = "下周" },
            new { id = "L2", quote = lines[1].Src, section = "todos", owner = "吴越", due = "周三下班前" },
            new { id = "L3", quote = lines[2].Src, section = "todos", owner = "吴越", due = "周三下班前" },
        } }));
        var items = Items(notes, "todos").ToList();
        foreach (var (task, wrongOwner, wrongDue, moment) in new[] {
            ("打印入馆证", "罗宁", "下周", lines[0].T), ("更新地图", "吴越", "周三", lines[1].T) })
        {
            Assert.Contains(items, x => x.Text.Contains(task) && x.T == moment);
            Assert.All(items.Where(x => x.Text.Contains(task)), x => {
                Assert.NotEqual(wrongOwner, x.Owner);
                Assert.DoesNotContain(wrongDue, x.Due ?? "");
            });
        }
        Assert.DoesNotContain(items, i => i.Text.Contains("排班"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeCannotAddEvenARealSourceLineThatItsChildrenNeverSelected(bool includeIntermediate)
    {
        var lines = Lines("保留咨询台的预算还在评估。", "我们决定将年报寄给东校区。");
        var locations = new[] { "南门", "北院", "少儿厅", "综合楼", "东侧连廊", "西馆", "展厅", "阅览区" };
        var concerns = new[] { "借书台高度", "视线遮挡", "热水间标识", "轮椅通道", "报刊架转角", "归还槽宽度", "出口照明", "服务台距离" };
        var chars = 0;
        var target = (includeIntermediate ? 3 : 1) * NotesBatch.MaxPromptChars + 500;
        for (var i = 0; chars < target; i++)
        {
            var src = $"第{i / 64 + 1}轮巡查记录的是{locations[(i / 8) % 8]}的{concerns[i % 8]}，现场意见已经附在第{i + 1}张登记卡后。";
            lines.Add(new() { Id = $"inventory-{i}", Src = src, T = 100 + 5 * i });
            chars += src.Length;
        }
        var leafCalls = 0;
        var rootCalls = 0;
        var intermediateCalls = 0;
        var notes = await Generate(lines, prompt =>
        {
            var addresses = Regex.Matches(prompt, @"(?m)^\[L(\d+) [^\]\r\n]+\] ");
            if (addresses.Count == 0)
            {
                Interlocked.Increment(ref intermediateCalls);
                Assert.DoesNotContain(lines[1].Src, prompt);
                return JsonText(new { extracts = new[] {
                    new { id = "L1", quote = lines[0].Src, section = "conclusions" },
                    new { id = "L2", quote = lines[1].Src, section = "conclusions" },
                } });
            }
            Interlocked.Increment(ref leafCalls);
            var n = addresses.Select(m => int.Parse(m.Groups[1].Value)).First(i => i != 2 && prompt.Contains(lines[i - 1].Src));
            return JsonText(new { extracts = new[] { new { id = $"L{n}", quote = lines[n - 1].Src, section = "" } } });
        }, prompt =>
        {
            Interlocked.Increment(ref rootCalls);
            Assert.DoesNotContain(lines[1].Src, prompt);
            return Task.FromResult(JsonText(new { extracts = new[] {
                new { id = "L1", quote = lines[0].Src, section = "conclusions" },
                new { id = "L2", quote = lines[1].Src, section = "conclusions" },
            }, summary = "董事会已同意追加预算" }));
        });
        Assert.True(leafCalls >= 2);
        Assert.Equal(includeIntermediate, intermediateCalls > 0);
        Assert.Equal(1, rootCalls);
        var view = JsonText(notes);
        Assert.Contains(lines[0].Src, view);
        Assert.DoesNotContain(Items(notes, "conclusions"), x => x.Text.Contains("咨询台"));
        Assert.DoesNotContain("东校区", view);
        Assert.DoesNotContain("追加预算", view);
    }
}
