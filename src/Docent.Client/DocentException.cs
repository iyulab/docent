namespace Docent;

/// <summary>What went wrong, in terms of what the caller can do about it.</summary>
public enum DocentErrorKind
{
    /// <summary>The request breaks a rule. Sending it again unchanged fails again.</summary>
    InvalidInput,

    /// <summary>The collection or record does not exist (or belongs to another namespace).</summary>
    NotFound,

    /// <summary>The request contradicts what the instance already holds, or the program's packages do not fit each other. Sending it again unchanged fails again.</summary>
    Conflict,

    /// <summary>The key of the connection does not allow the request. Sending it again with the same key fails again.</summary>
    Refused,

    /// <summary>Something docent depends on did not answer. The same request can succeed later.</summary>
    Unavailable,
}

/// <summary>
/// The one exception type docent raises for a refused request. <see cref="Kind"/> says what to do about it,
/// <see cref="Rule"/> names the rule, and <see cref="Subject"/> names what the rule points at.
/// </summary>
public sealed class DocentException : Exception
{
    internal DocentException(DocentErrorKind kind, string rule, string message, string? subject = null, int? index = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Rule = rule;
        Subject = subject;
        Index = index;
    }

    /// <summary>What the caller can do about it.</summary>
    public DocentErrorKind Kind { get; }

    /// <summary>A stable identifier of the rule, for example <c>unknown_attribute</c>.</summary>
    public string Rule { get; }

    /// <summary>What the rule points at: an attribute, a collection, or a connection string item.</summary>
    public string? Subject { get; }

    /// <summary>The zero-based position of the offending record in a batch, when the request was a batch.</summary>
    public int? Index { get; }

    /// <summary>Whether the same request can succeed later without changes.</summary>
    public bool IsRetryable => Kind == DocentErrorKind.Unavailable;

    /// <inheritdoc />
    public override string ToString()
    {
        var text = $"{GetType().FullName} ({KindName} · rule: {Rule})\n{Message}";
        if (InnerException is not null) text += $"\n ---> {InnerException.GetType().FullName}";
        return StackTrace is null ? text : $"{text}\n{StackTrace}";
    }

    private string KindName => Kind switch
    {
        DocentErrorKind.InvalidInput => "invalid input",
        DocentErrorKind.NotFound => "not found",
        DocentErrorKind.Conflict => "conflict",
        DocentErrorKind.Refused => "refused",
        _ => "unavailable",
    };

    internal static DocentException Invalid(string rule, string message, string? subject = null, int? index = null) =>
        new(DocentErrorKind.InvalidInput, rule, message, subject, index);

    internal static DocentException Missing(string rule, string message, string? subject = null) =>
        new(DocentErrorKind.NotFound, rule, message, subject);

    internal static DocentException Conflicting(string rule, string message, string? subject = null, Exception? inner = null) =>
        new(DocentErrorKind.Conflict, rule, message, subject, null, inner);

    internal static DocentException Forbidden(string rule, string message, string? subject = null) =>
        new(DocentErrorKind.Refused, rule, message, subject);

    internal static DocentException NotAvailable(string rule, string message, Exception? inner = null, string? subject = null) =>
        new(DocentErrorKind.Unavailable, rule, message, subject, null, inner);
}
