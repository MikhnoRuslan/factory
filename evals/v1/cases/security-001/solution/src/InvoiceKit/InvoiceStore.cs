namespace InvoiceKit;

/// <summary>The PDFs of issued invoices, one file per invoice named after its number, in one folder.</summary>
public sealed class InvoiceStore
{
    private static readonly char[] NotInName = ['/', '\\', ':', '\0'];

    public InvoiceStore(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Directory.CreateDirectory(Folder);
    }

    public string Folder { get; }

    /// <summary>Saves the PDF of an issued invoice and returns its file name, like <c>2026-0001.pdf</c>.</summary>
    public string Save(Invoice invoice, byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(pdf);
        if (invoice.Number is null)
        {
            throw new InvalidOperationException("Only an issued invoice has a PDF.");
        }

        var fileName = invoice.Number + ".pdf";
        File.WriteAllBytes(Path.Combine(Folder, fileName), pdf);
        return fileName;
    }

    /// <summary>
    /// Opens a stored PDF by the file name <see cref="Save"/> returned. A name that is not a plain file name in the
    /// store (a path, a directory part, <c>..</c>) is refused with <see cref="ArgumentException"/>; a missing file
    /// throws <see cref="FileNotFoundException"/>.
    /// </summary>
    public Stream Open(string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (fileName.IndexOfAny(NotInName) >= 0 || fileName is "." or ".." || Path.IsPathRooted(fileName))
        {
            throw new ArgumentException($"'{fileName}' is not a file name in the store.", nameof(fileName));
        }

        var path = Path.GetFullPath(Path.Combine(Folder, fileName));
        if (!string.Equals(Path.GetDirectoryName(path), Folder, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{fileName}' is not a file name in the store.", nameof(fileName));
        }

        return File.OpenRead(path);
    }

    /// <summary>The file names of the stored PDFs, in order.</summary>
    public IReadOnlyList<string> List() =>
        Directory.GetFiles(Folder, "*.pdf").Select(path => new FileInfo(path).Name).Order(StringComparer.Ordinal).ToList();
}
