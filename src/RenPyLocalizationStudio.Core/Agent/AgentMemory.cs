using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RenPyLocalizationStudio.Core.Agent;

public enum MemoryKind { Glossary, Character, Relationship, Address, Style, World, Summary }
public sealed record MemoryProposal(MemoryKind Kind, string Name, string Value, string Reason, string SourcePath, int SourceLine, long BaseRevision = 0);
public sealed record MemoryRevision(long Revision, Guid Job, MemoryProposal Proposal, bool Confirmed, bool Current);
public sealed class AgentMemory
{
    private readonly string _path;
    public AgentMemory(string registry, string projectId, string language)
    {
        var key = TranslationIdentity.Hash(projectId + "\n" + language);
        var directory = Directory.CreateDirectory(Path.Combine(registry, "memory")).FullName;
        _path = Path.Combine(directory, key + ".db");
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS memory(id INTEGER PRIMARY KEY,job TEXT NOT NULL,digest TEXT UNIQUE NOT NULL,
                payload TEXT NOT NULL,confirmed INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS active(kind INTEGER NOT NULL,name TEXT NOT NULL,id INTEGER NOT NULL,PRIMARY KEY(kind,name));
            """;
        command.ExecuteNonQuery();
        return db;
    }

    public long Propose(ProjectSnapshot snapshot, AgentJob job, MemoryProposal proposal)
    {
        if (job.Manifest.ProjectId != AgentPackage.ProjectId(snapshot) || snapshot.Language != job.Manifest.Language ||
            !Enum.IsDefined(proposal.Kind) || string.IsNullOrWhiteSpace(proposal.Name) || proposal.Name.Length > 256 ||
            string.IsNullOrWhiteSpace(proposal.Value) || proposal.Value.Length > 16000 || string.IsNullOrWhiteSpace(proposal.Reason))
            throw new InvalidDataException("记忆提案的项目、类型、名称、内容或理由无效。");
        if (AgentProjectTools.Source(snapshot, proposal.SourcePath, null, proposal.SourceLine, 1, default).Count != 1)
            throw new InvalidDataException("记忆提案缺少来源证据。");
        var payload = JsonSerializer.Serialize(proposal, AgentPackage.Json);
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO memory(job,digest,payload) VALUES($job,$digest,$payload);
            SELECT id FROM memory WHERE digest=$digest;
            """;
        command.Parameters.AddWithValue("$job", job.Manifest.JobId.ToString("N"));
        command.Parameters.AddWithValue("$digest", TranslationIdentity.Hash(job.Manifest.JobId.ToString("N") + payload));
        command.Parameters.AddWithValue("$payload", payload);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>当前生效（已确认且未被替代）的记忆条目，可用于翻译上下文与质量检查。</summary>
    public IReadOnlyList<MemoryProposal> Current() =>
        List().Where(row => row.Current && row.Confirmed).Select(row => row.Proposal).ToArray();

    public IReadOnlyList<MemoryRevision> List()
    {
        if (!File.Exists(_path)) return [];
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT m.id,job,payload,confirmed,a.id IS NOT NULL FROM memory m LEFT JOIN active a ON a.id=m.id ORDER BY m.id";
        using var reader = command.ExecuteReader();
        var result = new List<MemoryRevision>();
        while (reader.Read()) result.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)),
            JsonSerializer.Deserialize<MemoryProposal>(reader.GetString(2), AgentPackage.Json)!, reader.GetBoolean(3), reader.GetBoolean(4)));
        return result;
    }

    public void Confirm(long revision)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var query = db.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT payload FROM memory WHERE id=$id";
        query.Parameters.AddWithValue("$id", revision);
        if (query.ExecuteScalar() is not string payload) throw new InvalidDataException("找不到记忆修订。");
        var item = JsonSerializer.Deserialize<MemoryProposal>(payload, AgentPackage.Json)!;
        query.CommandText = "SELECT id FROM active WHERE name=$name AND kind=$kind";
        query.Parameters.AddWithValue("$name", item.Name);
        query.Parameters.AddWithValue("$kind", (int)item.Kind);
        var active = Convert.ToInt64(query.ExecuteScalar());
        if (active == revision) return;
        if (active != item.BaseRevision) throw new InvalidDataException("已确认版本发生变化，请根据当前术语重新修订。");
        query.CommandText = """
            INSERT INTO active VALUES($kind,$name,$id) ON CONFLICT(kind,name) DO UPDATE SET id=excluded.id;
            UPDATE memory SET confirmed=1 WHERE id=$id;
            """;
        query.ExecuteNonQuery();
        transaction.Commit();
    }

    public object Quality(ProjectSnapshot snapshot, CancellationToken token) =>
        Quality(token, TranslationReadSnapshot.Capture(snapshot), AgentEditorialTerms.Read(snapshot), List());

    internal object Quality(CancellationToken token, IReadOnlyList<TranslationReadEntry> entries,
        IReadOnlyList<GlossaryTerm> editorTerms, IReadOnlyList<MemoryRevision> memory)
    {
        var terms = editorTerms.Concat(memory.Where(row => row.Current && row.Proposal.Kind == MemoryKind.Glossary)
            .Select(row => new GlossaryTerm(row.Proposal.Name, row.Proposal.Value))).DistinctBy(term => term.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        var structural = new TranslationQualityService().Check(entries, token);
        return new
        {
            glossaryTerms = terms.Length,
            structural = structural.Select(issue => new { issue.Original, issue.Diagnostics }),
            terminology = entries.SelectMany(row =>
            {
                token.ThrowIfCancellationRequested();
                return GlossaryChecker.Check(row.Original ?? "", row.Translation, terms)
                    .Select(d => new { key = TranslationIdentity.Key(row), row.Impact, diagnostic = d });
            }).ToArray()
        };
    }
}
