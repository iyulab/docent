namespace Docent.Core;

/// <summary>Reads files. Implemented by the package that brings the readers.</summary>
internal interface IFileReading
{
    ReaderFacts ReaderFor(string name);

    /// <summary>Takes the text out of a file's content. It throws for nothing that a file can cause.</summary>
    Extraction Read(string name, byte[] content);
}
