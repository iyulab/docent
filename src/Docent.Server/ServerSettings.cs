using System.Globalization;

namespace Docent.Server;

/// <summary>What the server is told when it starts. Messages name the settings, never their values.</summary>
internal sealed record ServerSettings
{
    public const string ConnectionName = "DOCENT_CONNECTION", OperatorKeyName = "DOCENT_OPERATOR_KEY", UploadName = "DOCENT_MAX_UPLOAD_MB";
    private const int ShortestKey = 16;

    /// <summary>Where the instance is and which model it uses: the same connection string a program with the instance inside it takes.</summary>
    public required string Connection { get; init; }

    /// <summary>The key that issues and revokes the others.</summary>
    public required string OperatorKey { get; init; }

    /// <summary>The largest file accepted, in bytes.</summary>
    public long MaxUpload { get; init; } = 512L << 20;

    public static ServerSettings From(IConfiguration configuration)
    {
        string? Value(string name) => configuration[name] is { Length: > 0 } value ? value : null;

        var connection = Value(ConnectionName) ?? throw Missing(ConnectionName, "Give the connection string of the instance, for example 'Data Source=/data; Embedding=local; Model=/models/multilingual-e5-small'");
        var key = Value(OperatorKeyName) ?? throw Missing(OperatorKeyName, "It is the key that issues the keys programs connect with. Make up a long random one");
        if (key.Length < ShortestKey) throw Invalid(OperatorKeyName, $"must have at least {ShortestKey} characters");
        return new ServerSettings
        {
            Connection = connection,
            OperatorKey = key,
            MaxUpload = Whole(UploadName, 512, 2047) * (1L << 20),
        };

        int Whole(string name, int standard, int most) => Value(name) is not { } text ? standard
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= most ? number
            : throw Invalid(name, $"must be a whole number from 1 to {most}");
    }

    public static DocentException Invalid(string name, string why) => DocentException.Invalid("invalid_setting", $"The setting {name} {why}.", name);

    private static DocentException Missing(string name, string why) => DocentException.Invalid("missing_setting", $"The setting {name} is missing. {why}.", name);
}
