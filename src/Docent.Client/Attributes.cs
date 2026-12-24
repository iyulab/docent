using System.Collections.ObjectModel;

namespace Docent;

/// <summary>The type of an attribute's values.</summary>
public enum AttributeType
{
    /// <summary>Text, compared exactly.</summary>
    String,

    /// <summary>A number; 1 and 1.0 are the same value.</summary>
    Number,

    /// <summary>An instant. It must carry an offset and is kept in UTC, so equal instants are equal values.</summary>
    Date,

    /// <summary>True or false.</summary>
    Bool,
}

/// <summary>One entry of a collection's attribute dictionary.</summary>
/// <param name="Name">The attribute's name. docent does not interpret it.</param>
/// <param name="Type">The type of its values.</param>
/// <param name="Multi">Whether a record may hold several values.</param>
public sealed record AttributeDefinition(string Name, AttributeType Type, bool Multi = false)
{
    /// <summary>For example <c>tags (string, multi)</c>.</summary>
    public override string ToString() => $"{Name} ({Type.ToString().ToLowerInvariant()}{(Multi ? ", multi" : "")})";
}

/// <summary>Declares what a collection holds.</summary>
public sealed class CollectionBuilder
{
    private readonly List<AttributeDefinition> _attributes = [];

    internal CollectionBuilder()
    {
    }

    internal string? DescriptionText { get; private set; }

    internal ReadOnlyCollection<AttributeDefinition> Attributes => _attributes.AsReadOnly();

    /// <summary>Says in words what the collection is for.</summary>
    public CollectionBuilder Description(string text)
    {
        DescriptionText = text;
        return this;
    }

    /// <summary>Declares an attribute. The dictionary is closed: records and searches may use only declared attributes.</summary>
    public CollectionBuilder Attribute(string name, AttributeType type, bool multi = false)
    {
        _attributes.Add(new AttributeDefinition(name, type, multi));
        return this;
    }
}
