using System.Globalization;
using System.Text;
using Docent.Core;

namespace Docent;

/// <summary>What an instance knows about a collection.</summary>
/// <param name="Namespace">The namespace it belongs to.</param>
/// <param name="Name">Its name.</param>
/// <param name="Description">What it is for, if it was said.</param>
/// <param name="Attributes">Its declared attributes.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="Records">How many records it holds.</param>
/// <param name="LaggingRecords">How many of them have a version the index does not have yet.</param>
/// <param name="Documents">What it holds in documents.</param>
public sealed record CollectionInfo(
    string Namespace,
    string Name,
    string? Description,
    IReadOnlyList<AttributeDefinition> Attributes,
    DateTimeOffset CreatedAt,
    long Records,
    long LaggingRecords,
    DocumentCounts Documents)
{
    internal static CollectionInfo From(CollectionRow row, RecordCounts records, DocumentCounts? documents) => new(row.Namespace, row.Name, row.Description, row.Attributes, row.CreatedAt, records.Records, records.Lagging, documents ?? DocumentCounts.None);

    /// <summary>A few lines for people: the counts, then the attributes.</summary>
    public override string ToString()
    {
        var name = Namespace == DocentClient.DefaultNamespace ? Name : $"{Name} (namespace {Namespace})";
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{name} · {Records} {(Records == 1 ? "record" : "records")} · {LaggingRecords} lagging"));
        if (Description is not null) text.Append("\n  ").Append(Description);
        if (Documents.Documents > 0 || Documents.Folder is not null) text.Append("\n  ").Append(Documents);
        return text.Append("\n  ").Append(Attributes.Count == 0 ? "no attributes" : string.Join(" · ", Attributes)).ToString();
    }
}

/// <summary>What an instance knows about itself.</summary>
/// <param name="Location">Where it is. Never contains secrets.</param>
/// <param name="Store">The kind of store: <c>sqlite</c> or <c>postgres</c>.</param>
/// <param name="Format">The version of the storage format.</param>
/// <param name="EmbeddingSpace">The vectors it holds.</param>
/// <param name="Collections">Its collections, over all namespaces.</param>
public sealed record InstanceDescription(string Location, string Store, int Format, EmbeddingSpace EmbeddingSpace, IReadOnlyList<CollectionInfo> Collections)
{
    /// <summary>A short text for people.</summary>
    public override string ToString()
    {
        var text = new StringBuilder($"docent instance {Location} · store {Store} · format {Format}\nembedding space: {EmbeddingSpace}\ncollections:");
        if (Collections.Count == 0) text.Append(" none");
        foreach (var collection in Collections) text.Append("\n  ").Append(collection.ToString().Replace("\n", "\n  ", StringComparison.Ordinal));
        return text.ToString();
    }
}

/// <summary>The result of bringing the index up to date.</summary>
/// <param name="Status">What is still behind.</param>
/// <param name="Problem">Why something is still behind, when it is.</param>
public sealed record ReconcileResult(SyncStatus Status, string? Problem)
{
    /// <summary>One line for people.</summary>
    public override string ToString() => Problem is null ? Status.ToString() : $"{Status} · {Problem}";
}
