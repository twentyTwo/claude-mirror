using Xunit;

namespace ClaudeMirror.Core.Tests;

public class TranscriptParserTests
{
    private const string AssistantLine =
        """{"type":"assistant","message":{"model":"claude-opus-5","usage":{"input_tokens":100,"cache_creation_input_tokens":200,"cache_read_input_tokens":300,"output_tokens":400}},"uuid":"u1","timestamp":"2026-09-01T09:05:00.000Z","sessionId":"s1","cwd":"d:\\Repositories\\demo-app"}""";

    [Fact]
    public void ParsesAssistantLineWithAllFields()
    {
        var r = TranscriptParser.ParseLine(AssistantLine, "d--Repositories-demo-app");

        Assert.NotNull(r);
        Assert.Equal(new DateTimeOffset(2026, 9, 1, 9, 5, 0, TimeSpan.Zero), r!.Timestamp);
        Assert.Equal("s1", r.SessionId);
        Assert.Equal("u1", r.Uuid);
        Assert.Equal(@"d:\Repositories\demo-app", r.SessionCwd);
        Assert.Equal("claude-opus-5", r.Model);
        Assert.Equal(100, r.InputTokens);
        Assert.Equal(400, r.OutputTokens);
        Assert.Equal(200, r.CacheCreationTokens);
        Assert.Equal(300, r.CacheReadTokens);
        Assert.Equal(1000, r.TotalTokens);
    }

    [Theory]
    [InlineData("")]                                                     // empty
    [InlineData("not json at all")]                                      // malformed
    [InlineData("""{"type":"user","message":{"role":"user"}}""")]        // not assistant
    [InlineData("""{"type":"queue-operation","operation":"enqueue"}""")] // non-message type
    [InlineData("""{"type":"assistant"}""")]                             // no message
    [InlineData("""{"type":"assistant","message":{"model":"claude-opus-5"}}""")] // no usage
    [InlineData("""{"type":"assistant","message":{"usage":{}},"timestamp":"not-a-date"}""")] // bad timestamp
    public void SkipsNonUsageOrMalformedLines(string line)
    {
        Assert.Null(TranscriptParser.ParseLine(line, "x"));
    }

    [Fact]
    public void MissingOptionalFieldsDefaultInsteadOfFailing()
    {
        var line = """{"type":"assistant","message":{"model":"claude-opus-5","usage":{"input_tokens":5}},"timestamp":"2026-09-01T10:00:00Z"}""";
        var r = TranscriptParser.ParseLine(line, "d--Repositories-demo-app");

        Assert.NotNull(r);
        Assert.Equal(5, r!.InputTokens);
        Assert.Equal(0, r.OutputTokens);
        Assert.Equal(string.Empty, r.SessionId);
        Assert.Null(r.SessionCwd);
    }

    [Fact]
    public void SidechainAssistantEntriesAreCounted()
    {
        var line = """{"isSidechain":true,"type":"assistant","message":{"model":"claude-sonnet-5","usage":{"input_tokens":10,"output_tokens":20}},"uuid":"u2","timestamp":"2026-09-01T11:00:00Z","sessionId":"s1"}""";
        Assert.NotNull(TranscriptParser.ParseLine(line, "d--Repositories-demo-app"));
    }

    [Fact]
    public void ReadsGitBranchAndCountsToolCalls()
    {
        const string line =
            """{"type":"assistant","gitBranch":"feature/x","message":{"model":"claude-opus-5","content":[{"type":"text","text":"hi"},{"type":"tool_use","id":"t1"},{"type":"tool_use","id":"t2"}],"usage":{"input_tokens":1,"output_tokens":1}},"uuid":"u1","timestamp":"2026-09-01T09:05:00.000Z","sessionId":"s1"}""";
        var r = TranscriptParser.ParseLine(line, "x");

        Assert.NotNull(r);
        Assert.Equal("feature/x", r!.GitBranch);
        Assert.Equal(2, r.ToolCalls);
    }

    [Fact]
    public void ParsesSessionTitles()
    {
        var ai = TranscriptParser.ParseTitle("""{"type":"ai-title","aiTitle":" Fix login bug ","sessionId":"s1"}""");
        var custom = TranscriptParser.ParseTitle("""{"type":"custom-title","customTitle":"My work","sessionId":"s1"}""");

        Assert.Equal(("s1", "Fix login bug", false), ai);
        Assert.Equal(("s1", "My work", true), custom);
        Assert.Null(TranscriptParser.ParseTitle(AssistantLine));
        Assert.Null(TranscriptParser.ParseTitle("""{"type":"ai-title","sessionId":"s1"}"""));
    }
}
