namespace Docent;

/// <summary>What docent accepts. Limits marked as defaults can be set when an instance is created, through its connection string.</summary>
public static class DocentLimits
{
    /// <summary>Longest namespace key, collection name or attribute name, in characters.</summary>
    public const int MaxNameLength = 200;

    /// <summary>Longest record ID, in characters.</summary>
    public const int MaxIdLength = 400;

    /// <summary>Longest document name, in characters.</summary>
    public const int MaxDocumentNameLength = 2_000;

    /// <summary>Most attributes a collection can declare.</summary>
    public const int MaxAttributes = 100;

    /// <summary>
    /// The most combinations of values the conditions of one search may allow: three speakers in two rooms are six.
    /// Each combination is looked up by itself.
    /// </summary>
    public const int MaxConditionCombinations = 32;

    /// <summary>Most records or documents one search can be narrowed to by ID or name.</summary>
    public const int MaxAmong = 1_000;

    /// <summary>Longest value of a string attribute, in characters.</summary>
    public const int MaxAttributeValueLength = 1000;

    /// <summary>Longest record text, in characters, unless the instance was created with <c>Max Text Length</c>.</summary>
    public const int DefaultMaxTextLength = 32_000;

    /// <summary>Most records in one batch, unless the instance was created with <c>Max Batch Size</c>.</summary>
    public const int DefaultMaxBatchSize = 500;

    /// <summary>Most results of one search, unless the instance was created with <c>Max Results</c>.</summary>
    public const int DefaultMaxResults = 100;

    /// <summary>
    /// Longest passage a document is cut into, in characters, unless the instance was created with <c>Max Passage Length</c>.
    /// A model that counts its tokens shortens passages further, to what it takes.
    /// </summary>
    public const int DefaultMaxPassageLength = 1_000;

    /// <summary>Longest query, in characters, unless the instance was created with <c>Max Query Length</c>.</summary>
    public const int DefaultMaxQueryLength = 4_000;
}
