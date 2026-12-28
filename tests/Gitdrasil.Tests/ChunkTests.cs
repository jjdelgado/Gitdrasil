using System.Text;
using Gitdrasil.Core;
using Xunit;

namespace Gitdrasil.Tests;

public sealed class ChunkTests : IDisposable
{
    private readonly Sandbox _s = new();
    private readonly string _d;
    private readonly WorkingTree _tree;

    public ChunkTests()
    {
        _d = _s.Clone("r");
        foreach (var (k, v) in new[] { ("user.name", "t"), ("user.email", "t@example.invalid"), ("commit.gpgsign", "false"), ("core.autocrlf", "false") })
            _s.Git(_d, "config", k, v);
        _tree = new WorkingTree(_d, Sandbox.Runner);
    }

    public void Dispose() => _s.Dispose();

    private static string Numbers(params (int Line, string Text)[] changes) =>
        string.Concat(Enumerable.Range(1, 40).Select(i => (changes.FirstOrDefault(c => c.Line == i).Text ?? i.ToString()) + "\n"));

    private string Read(string file) => File.ReadAllText(Path.Combine(_d, file));
    /// <summary>The staged content, exactly.</summary>
    private string Index(string file) => Sandbox.Runner.RunAsync(_d, ["show", ":" + file]).GetAwaiter().GetResult().StdOut;

    private async Task<(FileChange File, List<DiffChunk> Chunks)> Chunks(string file, bool staged = false)
    {
        var f = (await _tree.GetChangesAsync()).Files!.Single(x => x.Path == file && (staged ? x.IsStaged : x.IsUnstaged));
        return (f, [.. (await _tree.GetDiffAsync(f, staged)).Where(l => l.Chunk != null).Select(l => l.Chunk!)]);
    }

    private static void Ok(OpResult r) => Assert.True(r.Outcome == Outcome.Success, r.Message);

    [Fact]
    public async Task One_chunk_is_staged_unstaged_and_reverted()
    {
        _s.Commit(_d, "n.txt", Numbers());
        var both = Numbers((5, "five"), (30, "thirty"));
        Sandbox.Write(_d, "n.txt", both);
        var (f, chunks) = await Chunks("n.txt");
        Assert.Equal(2, chunks.Count);

        Ok(await _tree.StageChunkAsync(f, chunks[1]));
        Assert.Equal(Numbers((30, "thirty")), Index("n.txt"));
        Assert.Equal(both, Read("n.txt")); // the file on disk is untouched

        (f, chunks) = await Chunks("n.txt");
        Ok(await _tree.RevertChunkAsync(f, Assert.Single(chunks)));
        Assert.Equal(Numbers((30, "thirty")), Read("n.txt"));
        Assert.Equal(Numbers((30, "thirty")), Index("n.txt")); // what was staged stays

        (f, chunks) = await Chunks("n.txt", staged: true);
        Ok(await _tree.UnstageChunkAsync(f, Assert.Single(chunks)));
        Assert.Equal(Numbers(), Index("n.txt"));
        Assert.Equal(Numbers((30, "thirty")), Read("n.txt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Among_identical_blocks_the_chosen_one_changes(bool revert)
    {
        // Twelve identical blocks. The first chunk adds two blocks' worth of lines, so the later chunk's old and new line numbers differ.
        const string block = "{\n  a\n  b\n  c\n  d\n  e\n  f\n  g\n}\n";
        var old = string.Concat(Enumerable.Repeat(block, 12));
        _s.Commit(_d, "same.txt", old);
        var blocks = Enumerable.Repeat(block, 12).ToList();
        blocks[8] = block.Replace("  d\n", "  D\n");
        var added = string.Concat(Enumerable.Range(1, 18).Select(i => $"new {i}\n"));
        Sandbox.Write(_d, "same.txt", added + string.Concat(blocks));
        var (f, chunks) = await Chunks("same.txt");
        Assert.Equal(2, chunks.Count);
        if (revert)
        {
            Ok(await _tree.RevertChunkAsync(f, chunks[1]));
            Assert.Equal(added + old, Read("same.txt"));
        }
        else
        {
            Ok(await _tree.StageChunkAsync(f, chunks[1]));
            Assert.Equal(string.Concat(blocks), Index("same.txt"));
        }
    }

    [Fact]
    public async Task A_file_that_changed_since_is_left_alone()
    {
        _s.Commit(_d, "n.txt", Numbers());
        Sandbox.Write(_d, "n.txt", Numbers((5, "five")));
        var (f, chunks) = await Chunks("n.txt");
        Sandbox.Write(_d, "n.txt", Numbers((5, "FIVE")));
        foreach (var r in new[] { await _tree.StageChunkAsync(f, chunks[0]), await _tree.RevertChunkAsync(f, chunks[0]) })
        {
            Assert.Equal(Outcome.Failed, r.Outcome);
            Assert.Contains("changed since", r.Message);
        }
        Assert.Equal(Numbers((5, "FIVE")), Read("n.txt"));
        Assert.Equal(Numbers(), Index("n.txt"));
    }

    [Theory]
    [InlineData("crlf.txt", "a\r\nb\r\nc\r\n", "a\r\nB\r\nc\r\n")]
    [InlineData("no newline.txt", "a\nb", "a\nB")]
    [InlineData("newline added.txt", "a\nb", "a\nb\n")]
    [InlineData("Größe ñ.txt", "é\nold\n", "é\n日本 ü\n")]
    [InlineData("blank.txt", "a\n\n\nb\n", "a\n\n\nB\n")]
    [InlineData("spaces.txt", "a\nb\n", "a\nb  \t\n")]
    [InlineData("emptied.txt", "a\nb\n", "")]
    [InlineData("filled.txt", "", "a\nb\n")]
    [InlineData("dashes.txt", "-- x\n++ y\n@@ z\n", "-- x\n+++ y\n@@ -1 +1 @@\n")]
    public async Task Contents_survive_exactly(string file, string old, string now)
    {
        // Settings that change how git prints a diff or applies a patch.
        foreach (var (k, v) in new[] { ("diff.noprefix", "true"), ("diff.context", "0"), ("diff.suppressBlankEmpty", "true"), ("apply.whitespace", "fix"), ("apply.ignoreWhitespace", "change") })
            _s.Git(_d, "config", k, v);
        _s.Commit(_d, file, old);
        Sandbox.Write(_d, file, now);
        var (f, chunks) = await Chunks(file);
        Ok(await _tree.StageChunkAsync(f, Assert.Single(chunks)));
        Assert.Equal(now, Index(file));

        (f, chunks) = await Chunks(file, staged: true);
        Ok(await _tree.UnstageChunkAsync(f, Assert.Single(chunks)));
        Assert.Equal(old, Index(file));

        (f, chunks) = await Chunks(file);
        Ok(await _tree.RevertChunkAsync(f, Assert.Single(chunks)));
        Assert.Equal(old, Read(file));
    }

    [Fact]
    public async Task Windows_line_endings_converted_by_git_stay_on_disk()
    {
        _s.Git(_d, "config", "core.autocrlf", "true");
        var crlf = Numbers().Replace("\n", "\r\n");
        _s.Commit(_d, "n.txt", crlf);
        Sandbox.Write(_d, "n.txt", Numbers((5, "five"), (30, "thirty")).Replace("\n", "\r\n"));
        var (f, chunks) = await Chunks("n.txt");
        Ok(await _tree.StageChunkAsync(f, chunks[0]));
        Assert.Equal(Numbers((5, "five")), Index("n.txt"));
        (f, chunks) = await Chunks("n.txt");
        Ok(await _tree.RevertChunkAsync(f, Assert.Single(chunks)));
        Assert.Equal(Numbers((5, "five")).Replace("\n", "\r\n"), Read("n.txt"));
    }

    [Fact]
    public async Task Text_that_is_not_utf8_is_refused_rather_than_damaged()
    {
        var file = Path.Combine(_d, "latin.txt");
        File.WriteAllBytes(file, Encoding.Latin1.GetBytes("caf\u00e9\nx\n"));
        _s.Git(_d, "add", "."); _s.Git(_d, "commit", "-qm", "latin");
        var bytes = Encoding.Latin1.GetBytes("caf\u00e9\ny\n");
        File.WriteAllBytes(file, bytes);
        var (f, chunks) = await Chunks("latin.txt");
        Assert.Contains("not UTF-8", (await _tree.StageChunkAsync(f, chunks[0])).Message);
        Assert.Contains("not UTF-8", (await _tree.RevertChunkAsync(f, chunks[0])).Message);
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Unstaging_a_chunk_of_a_renamed_file_keeps_the_rename()
    {
        _s.Commit(_d, "n.txt", Numbers());
        _s.Git(_d, "mv", "n.txt", "m.txt");
        Sandbox.Write(_d, "m.txt", Numbers((5, "five"), (30, "thirty")));
        _s.Git(_d, "add", "-A");
        var (f, chunks) = await Chunks("m.txt", staged: true);
        Assert.Equal(ChangeKind.Renamed, f.Kind);
        Ok(await _tree.UnstageChunkAsync(f, chunks[0]));
        Assert.Equal(Numbers((30, "thirty")), Index("m.txt"));
        Assert.DoesNotContain("n.txt", _s.Git(_d, "ls-files"));
    }

    [Fact]
    public async Task New_and_deleted_files_have_no_chunk_actions()
    {
        Sandbox.Write(_d, "new.txt", "a\n");
        File.Delete(Path.Combine(_d, "file.txt"));
        Assert.Empty((await Chunks("new.txt")).Chunks);
        Assert.Empty((await Chunks("file.txt")).Chunks);
        _s.Git(_d, "add", "-A");
        Assert.Empty((await Chunks("new.txt", staged: true)).Chunks);
    }

    [Fact]
    public async Task A_chunk_cut_off_by_the_line_limit_has_no_actions()
    {
        _s.Commit(_d, "big.txt", Numbers());
        Sandbox.Write(_d, "big.txt", Numbers((3, "three")) + string.Concat(Enumerable.Range(0, DiffLine.MaxLines + 10).Select(i => $"x{i}\n")));
        Assert.Single((await Chunks("big.txt")).Chunks); // the first chunk is shown whole, the second is not
    }

    [Fact]
    public async Task Commit_messages_keep_their_accents()
    {
        Sandbox.Write(_d, "file.txt", "2");
        _s.Git(_d, "add", "-A");
        Ok(await _tree.CommitAsync("Olá, São João ✓"));
        Assert.Equal("Olá, São João ✓", _s.Git(_d, "log", "-1", "--format=%s"));
    }
}
