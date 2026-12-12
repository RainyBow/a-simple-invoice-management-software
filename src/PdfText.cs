using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

internal static class EmbeddedLibraries
{
    private static readonly Dictionary<string, Assembly> Loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

    public static void Register()
    {
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
    }

    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name;
        lock (Loaded)
        {
            Assembly assembly;
            if (Loaded.TryGetValue(name, out assembly)) return assembly;
            using (Stream stream = typeof(EmbeddedLibraries).Assembly.GetManifestResourceStream("Libraries." + name + ".dll"))
            {
                if (stream == null) return null;
                using (var bytes = new MemoryStream())
                {
                    stream.CopyTo(bytes);
                    assembly = Assembly.Load(bytes.ToArray());
                    Loaded.Add(name, assembly);
                    return assembly;
                }
            }
        }
    }
}

internal static class PdfText
{
    public static string[] Read(string path)
    {
        try
        {
            using (PdfDocument document = PdfDocument.Open(path))
                return document.GetPages().Select(Rows).ToArray();
        }
        catch (Exception)
        {
            // Encrypted, scanned and unsupported PDFs still go through the image importer.
            return new string[0];
        }
    }

    private static string Rows(Page page)
    {
        var lines = new List<List<Letter>>();
        foreach (Letter letter in page.Letters.Where(letter =>
            !String.IsNullOrWhiteSpace(letter.Value) && Math.Abs(letter.StartBaseLine.Y - letter.EndBaseLine.Y) < 1)
            .OrderByDescending(letter => letter.StartBaseLine.Y))
        {
            List<Letter> line = lines.LastOrDefault();
            double tolerance = Math.Max(1.2, Math.Min(4, letter.PointSize * 0.44));
            if (line == null || line[0].StartBaseLine.Y - letter.StartBaseLine.Y > tolerance)
            {
                line = new List<Letter>();
                lines.Add(line);
            }
            line.Add(letter);
        }
        return String.Join("\n", lines.Select(line =>
            String.Concat(line.OrderBy(letter => letter.StartBaseLine.X).Select(letter => letter.Value))));
    }
}
