using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.MemoryStream.Abstract;

namespace Soenneker.Gen.Razor.Sitemaps.BuildTasks;

public sealed partial class RazorSitemapGeneratorWriteRunner : Abstract.IRazorSitemapGeneratorWriteRunner
{
    private const string _sitemapAttributeName = "Soenneker.Razor.Sitemap.SitemapAttribute";
    private const string _sitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";

    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IMemoryStreamUtil _memoryStreamUtil;

    public RazorSitemapGeneratorWriteRunner(IFileUtil fileUtil, IDirectoryUtil directoryUtil, IMemoryStreamUtil memoryStreamUtil)
    {
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _memoryStreamUtil = memoryStreamUtil;
    }

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        Dictionary<string, string> map = ParseArgs(args);
        if (!map.TryGetValue("--projectDir", out string? projectDir) || string.IsNullOrWhiteSpace(projectDir))
            return Fail("Missing required --projectDir");

        projectDir = Path.GetFullPath(projectDir.Trim().Trim('"'));

        string? targetPath = null;
        if (map.TryGetValue("--targetPath", out string? suppliedTargetPath) && !string.IsNullOrWhiteSpace(suppliedTargetPath))
            targetPath = Path.GetFullPath(suppliedTargetPath.Trim().Trim('"'));

        string baseUrl = GetOptional(map, "--baseUrl") ?? "";
        string outputPath = GetOptional(map, "--outputPath") ?? Path.Combine("wwwroot", "sitemap.xml");
        string? defaultChangeFrequency = GetOptional(map, "--defaultChangeFrequency");
        double? defaultPriority = TryParseNullableDouble(GetOptional(map, "--defaultPriority"));
        bool includeUnannotatedPages = TryParseBoolean(GetOptional(map, "--includeUnannotatedPages"), defaultValue: true);

        string outputFullPath = Path.IsPathRooted(outputPath) ? outputPath : Path.Combine(projectDir, outputPath);

        try
        {
            List<SitemapEntry> entries;
            if (!string.IsNullOrWhiteSpace(targetPath) && await _fileUtil.Exists(targetPath, cancellationToken) &&
                TryDiscoverFromCompiledAssembly(targetPath, includeUnannotatedPages, out List<SitemapEntry>? compiledEntries))
            {
                entries = compiledEntries;
                SelectRoutes(entries);
                await AddSourceLastModified(entries, projectDir, cancellationToken);
            }
            else
            {
                entries = await DiscoverFromRazorFiles(projectDir, includeUnannotatedPages, cancellationToken);
                SelectRoutes(entries);
            }

            bool written = await WriteSitemap(outputFullPath, baseUrl, entries, defaultChangeFrequency, defaultPriority, cancellationToken);
            Console.WriteLine(written
                ? $"Generated Razor sitemap with {entries.Count} URLs at {outputFullPath}"
                : $"Razor sitemap is unchanged with {entries.Count} URLs at {outputFullPath}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            return Fail($"Failed to generate Razor sitemap: {e.Message}");
        }

        return 0;
    }

    private static void SelectRoutes(List<SitemapEntry> entries)
    {
        var unique = new Dictionary<string, SitemapEntry>(entries.Count, StringComparer.Ordinal);
        foreach (SitemapEntry entry in entries)
        {
            if (entry.Metadata.Exclude)
                continue;

            string route = NormalizeUrl(entry.Metadata.Url ?? entry.Route);
            if (!unique.TryAdd(route, entry) && entry.Metadata.HasAnyValue && !unique[route].Metadata.HasAnyValue)
                unique[route] = entry;
        }

        entries.Clear();
        foreach ((string route, SitemapEntry entry) in unique)
            entries.Add(route == entry.Route ? entry : entry with { Route = route });

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Route, right.Route));
    }

    private async ValueTask<List<SitemapEntry>> DiscoverFromRazorFiles(string projectDir, bool includeUnannotatedPages, CancellationToken cancellationToken)
    {
        string[] files = EnumerateRazorFiles(projectDir).ToArray();
        var byFile = new List<SitemapEntry>?[files.Length];
        await Parallel.ForAsync(0, files.Length, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
            CancellationToken = cancellationToken
        }, async (index, token) =>
        {
            string file = files[index];
            string content = await _fileUtil.Read(file, log: false, token);
            if (content.Contains("@*", StringComparison.Ordinal))
                content = RazorCommentRegex().Replace(content, string.Empty);
            if (!content.Contains("@page", StringComparison.Ordinal) || !PageRegex().IsMatch(content))
                return;

            SitemapMetadata metadata = ParseRazorSitemapAttribute(content);
            if (!includeUnannotatedPages && !metadata.HasAnyValue)
                return;

            string? sourceLastModified = metadata.LastModified is null ? await GetSourceLastModified(file, token) : null;
            string componentName = GetComponentName(file);
            foreach (ValueMatch match in PageRegex().EnumerateMatches(content))
            {
                ReadOnlySpan<char> directive = content.AsSpan(match.Index, match.Length);
                ReadOnlySpan<char> route = directive[(directive.IndexOf('"') + 1)..^1].Trim();
                if (ShouldIncludeRoute(route, componentName, metadata))
                    (byFile[index] ??= []).Add(new SitemapEntry(route.ToString(), metadata, componentName, sourceLastModified));
            }
        });

        // Duplicate routes retain their original discovery order regardless of worker completion.
        var entries = new List<SitemapEntry>();
        foreach (List<SitemapEntry>? pages in byFile)
            if (pages is not null) entries.AddRange(pages);
        return entries;
    }

    private async ValueTask<string?> GetSourceLastModified(string file, CancellationToken cancellationToken)
    {
        DateTimeOffset? lastModified = await _fileUtil.GetLastModified(file, cancellationToken);
        return lastModified?.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static SitemapMetadata ParseRazorSitemapAttribute(string content)
    {
        Match match = SitemapAttributeRegex().Match(content);
        if (!match.Success)
            return SitemapMetadata.Empty;

        return ParseAttributeText(match.Groups["attribute"].ValueSpan);
    }

    private static SitemapMetadata ParseAttributeText(ReadOnlySpan<char> arguments)
    {
        int open = arguments.IndexOf('(');
        int close = arguments.LastIndexOf(')');
        if (open >= 0 && close > open)
            arguments = arguments[(open + 1)..close];

        var metadata = new SitemapMetadata();

        int start = 0;
        bool quoted = false;
        for (int i = 0; i <= arguments.Length; i++)
        {
            if (i < arguments.Length)
            {
                if (arguments[i] == '"')
                    quoted = !quoted;
                if (arguments[i] != ',' || quoted)
                    continue;
            }

            ReadOnlySpan<char> assignment = arguments[start..i].Trim();
            start = i + 1;
            int equalsIndex = assignment.IndexOf('=');
            if (equalsIndex <= 0)
                continue;

            ReadOnlySpan<char> key = assignment[..equalsIndex].Trim();
            ReadOnlySpan<char> value = assignment[(equalsIndex + 1)..].Trim();

            if (key.Equals("Exclude", StringComparison.OrdinalIgnoreCase))
                metadata.Exclude = TryParseBoolean(value, false);
            else if (key.Equals("Url", StringComparison.OrdinalIgnoreCase))
                metadata.Url = Unquote(value);
            else if (key.Equals("ChangeFrequency", StringComparison.OrdinalIgnoreCase))
                metadata.ChangeFrequency = Unquote(value);
            else if (key.Equals("Priority", StringComparison.OrdinalIgnoreCase))
                metadata.Priority = TryParseNullableDouble(value);
            else if (key.Equals("LastModified", StringComparison.OrdinalIgnoreCase))
                metadata.LastModified = Unquote(value);
        }

        return metadata;
    }


    private async ValueTask AddSourceLastModified(List<SitemapEntry> entries, string projectDir, CancellationToken cancellationToken)
    {
        var componentNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SitemapEntry entry in entries)
            if (entry.Metadata.LastModified is null) componentNames.Add(entry.ComponentName);

        if (componentNames.Count == 0)
            return;

        var lastModifiedByComponent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lookup = componentNames.GetAlternateLookup<ReadOnlySpan<char>>();

        foreach (string file in EnumerateRazorFiles(projectDir))
        {
            cancellationToken.ThrowIfCancellationRequested();

            ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(file.AsSpan());
            if (stem.Contains('.')) stem = GetComponentName(file);
            if (!lookup.TryGetValue(stem, out string? componentName))
                continue;

            string? lastModified = await GetSourceLastModified(file, cancellationToken);
            if (lastModified is not null)
                lastModifiedByComponent[componentName] = lastModified;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            SitemapEntry entry = entries[i];
            if (lastModifiedByComponent.TryGetValue(entry.ComponentName, out string? lastModified))
                entries[i] = entry with { SourceLastModified = lastModified };
        }
    }

    private static bool TryDiscoverFromCompiledAssembly(string targetPath, bool includeUnannotatedPages, out List<SitemapEntry> entries)
    {
        entries = [];
        try
        {
            using FileStream stream = File.OpenRead(targetPath);
            using var pe = new PEReader(stream);
            MetadataReader reader = pe.GetMetadataReader();
            var routes = new List<string>();

            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                TypeDefinition type = reader.GetTypeDefinition(handle);
                routes.Clear();
                var metadata = SitemapMetadata.Empty;

                foreach (CustomAttributeHandle attributeHandle in type.GetCustomAttributes())
                {
                    CustomAttribute attribute = reader.GetCustomAttribute(attributeHandle);
                    string? name = GetAttributeTypeName(reader, attribute);
                    if (name != _sitemapAttributeName && name != "Microsoft.AspNetCore.Components.RouteAttribute")
                        continue;

                    BlobReader blob = reader.GetBlobReader(attribute.Value);
                    if (blob.ReadUInt16() != 1)
                        throw new BadImageFormatException("Invalid custom attribute prolog.");

                    if (name == _sitemapAttributeName)
                        metadata = ReadSitemapMetadata(ref blob);
                    else if (blob.ReadSerializedString() is { } route)
                        routes.Add(route);
                }

                if (routes.Count == 0 || (!includeUnannotatedPages && !metadata.HasAnyValue))
                    continue;

                string componentName = reader.GetString(type.Name);
                foreach (string route in routes)
                {
                    if (ShouldIncludeRoute(route, componentName, metadata))
                        entries.Add(new SitemapEntry(route, metadata, componentName, null));
                }
            }

            return true;
        }
        catch
        {
            entries = [];
            return false;
        }
    }

    private static string? GetAttributeTypeName(MetadataReader reader, CustomAttribute attribute)
    {
        EntityHandle typeHandle = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
            _ => default
        };

        if (typeHandle.Kind == HandleKind.TypeReference)
        {
            TypeReference type = reader.GetTypeReference((TypeReferenceHandle)typeHandle);
            return MatchAttribute(reader, type.Namespace, type.Name);
        }

        if (typeHandle.Kind == HandleKind.TypeDefinition)
        {
            TypeDefinition type = reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle);
            return MatchAttribute(reader, type.Namespace, type.Name);
        }

        return null;
    }

    private static string? MatchAttribute(MetadataReader reader, StringHandle ns, StringHandle name)
    {
        MetadataStringComparer comparer = reader.StringComparer;
        if (comparer.Equals(name, "RouteAttribute") && comparer.Equals(ns, "Microsoft.AspNetCore.Components"))
            return "Microsoft.AspNetCore.Components.RouteAttribute";
        if (comparer.Equals(name, "SitemapAttribute") && comparer.Equals(ns, "Soenneker.Razor.Sitemap"))
            return _sitemapAttributeName;

        return null;
    }

    private static SitemapMetadata ReadSitemapMetadata(ref BlobReader blob)
    {
        // SitemapAttribute has no constructor parameters. Its named values use
        // ECMA-335 custom attribute serialization, independent of loaded CLR types.
        var metadata = new SitemapMetadata();
        int count = blob.ReadUInt16();
        for (var i = 0; i < count; i++)
        {
            byte kind = blob.ReadByte();
            if (kind is not (0x53 or 0x54))
                throw new BadImageFormatException("Invalid custom attribute member kind.");

            byte type = blob.ReadByte();
            string? name = blob.ReadSerializedString();
            object? value = type switch
            {
                0x02 => blob.ReadBoolean(),
                0x0d => blob.ReadDouble(),
                0x0e => blob.ReadSerializedString(),
                _ => throw new BadImageFormatException("Unsupported sitemap attribute value type.")
            };

            switch (name)
            {
                case "Exclude": metadata.Exclude = value is true; break;
                case "Url": metadata.Url = value as string; break;
                case "ChangeFrequency": metadata.ChangeFrequency = value as string; break;
                case "Priority" when value is double priority && !double.IsNaN(priority): metadata.Priority = priority; break;
                case "LastModified": metadata.LastModified = value as string; break;
            }
        }

        return metadata;
    }

    private async ValueTask<bool> WriteSitemap(string outputPath, string baseUrl, IReadOnlyCollection<SitemapEntry> entries, string? defaultChangeFrequency,
        double? defaultPriority, CancellationToken cancellationToken)
    {
        string? outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(outputDir))
            await _directoryUtil.Create(outputDir, log: false, cancellationToken);

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true
        };

        using MemoryStream stream = await _memoryStreamUtil.Get(cancellationToken);
        using var writer = XmlWriter.Create(stream, settings);
        writer.WriteStartDocument();
        writer.WriteStartElement("urlset", _sitemapNamespace);

        foreach (SitemapEntry entry in entries)
        {
            string location = BuildLocation(baseUrl, entry.Route);

            writer.WriteStartElement("url", _sitemapNamespace);
            writer.WriteElementString("loc", _sitemapNamespace, location);

            string? lastModified = entry.Metadata.LastModified ?? entry.SourceLastModified;
            if (!string.IsNullOrWhiteSpace(lastModified))
            {
                if (!IsValidLastModified(lastModified))
                    throw new InvalidOperationException($"Invalid sitemap last-modified value '{lastModified}' for '{entry.Route}'.");
                writer.WriteElementString("lastmod", _sitemapNamespace, lastModified);
            }

            string? changeFrequency = entry.Metadata.ChangeFrequency ?? defaultChangeFrequency;
            if (!string.IsNullOrWhiteSpace(changeFrequency))
            {
                string normalizedChangeFrequency = NormalizeChangeFrequency(changeFrequency, entry.Route);
                writer.WriteElementString("changefreq", _sitemapNamespace, normalizedChangeFrequency);
            }

            double? priority = entry.Metadata.Priority ?? defaultPriority;
            if (priority is not null)
            {
                if (!double.IsFinite(priority.Value) || priority.Value is < 0 or > 1)
                    throw new InvalidOperationException($"Sitemap priority for '{entry.Route}' must be between 0 and 1.");
                writer.WriteElementString("priority", _sitemapNamespace, priority.Value.ToString("0.0##", CultureInfo.InvariantCulture));
            }

            writer.WriteEndElement();
        }

        writer.WriteEndElement();
        writer.WriteEndDocument();
        writer.Flush();

        if (await _fileUtil.Exists(outputPath, cancellationToken) && await Matches(outputPath, stream, cancellationToken))
            return false;

        stream.Position = 0;
        await _fileUtil.WriteAtomically(outputPath, (destination, token) => new ValueTask(stream.CopyToAsync(destination, token)),
            log: false, cancellationToken);

        return true;
    }

    private async ValueTask<bool> Matches(string path, MemoryStream content, CancellationToken cancellationToken)
    {
        await using FileStream file = _fileUtil.OpenRead(path, log: false);
        if (file.Length != content.Length)
            return false;

        content.Position = 0;
        const int chunkSize = 16384;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize * 2);
        try
        {
            int count;
            while ((count = content.Read(buffer, 0, chunkSize)) != 0)
            {
                await file.ReadExactlyAsync(buffer.AsMemory(chunkSize, count), cancellationToken);
                if (!buffer.AsSpan(0, count).SequenceEqual(buffer.AsSpan(chunkSize, count)))
                    return false;
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string BuildLocation(string baseUrl, string route)
    {
        if (!route.StartsWith('/') && Uri.TryCreate(route, UriKind.Absolute, out Uri? absolute))
            return ValidateSitemapUri(absolute, route);

        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException($"RazorSitemapBaseUrl is required for relative route '{route}'.");

        string combined = string.Concat(baseUrl.AsSpan().TrimEnd('/'), "/", route.AsSpan().TrimStart('/'));
        if (!Uri.TryCreate(combined, UriKind.Absolute, out Uri? combinedUri))
            throw new InvalidOperationException($"RazorSitemapBaseUrl '{baseUrl}' does not form a valid absolute URL.");

        return ValidateSitemapUri(combinedUri, combined);
    }

    private static string ValidateSitemapUri(Uri uri, string value)
    {
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"Sitemap URL '{value}' must use HTTP or HTTPS.");

        return uri.AbsoluteUri;
    }

    private static string NormalizeChangeFrequency(string value, string route)
    {
        string normalized = value.Trim().ToLowerInvariant();
        return normalized is "always" or "hourly" or "daily" or "weekly" or "monthly" or "yearly" or "never"
            ? normalized
            : throw new InvalidOperationException($"Invalid sitemap change frequency '{value}' for '{route}'.");
    }

    private static bool IsValidLastModified(string value)
    {
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
    }

    private static string NormalizeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "/";

        url = url.Trim();
        return url.StartsWith('/') || Uri.TryCreate(url, UriKind.Absolute, out _) ? url : "/" + url;
    }

    private static bool ShouldIncludeRoute(ReadOnlySpan<char> route, string componentName, SitemapMetadata metadata)
    {
        if (route.IsWhiteSpace())
            return false;

        if (metadata.Url is null && route.ContainsAny('{', '*'))
            return false;

        return metadata.HasAnyValue || (!IsDefaultExcludedComponent(componentName) && !IsDefaultExcludedRoute(route));
    }

    private static bool IsDefaultExcludedComponent(string componentName)
    {
        ReadOnlySpan<char> name = componentName.AsSpan().TrimStart('_');
        return name.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("NotFound", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("404", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Layout", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Imports", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDefaultExcludedRoute(ReadOnlySpan<char> route)
    {
        ReadOnlySpan<char> normalized = route.Trim().Trim('/');
        return normalized.Equals("error", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("not-found", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("notfound", StringComparison.OrdinalIgnoreCase) ||
               normalized.SequenceEqual("404");
    }

    private static IEnumerable<string> EnumerateRazorFiles(string directory)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 };
        return new FileSystemEnumerable<string>(directory, static (ref FileSystemEntry entry) => entry.ToFullPath(), options)
        {
            ShouldRecursePredicate = static (ref FileSystemEntry entry) =>
                !entry.FileName.Equals("obj", StringComparison.OrdinalIgnoreCase) &&
                !entry.FileName.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                !entry.FileName.Equals("node_modules", StringComparison.OrdinalIgnoreCase) &&
                !entry.FileName.Equals(".git", StringComparison.OrdinalIgnoreCase),
            ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                !entry.IsDirectory && entry.FileName.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string GetComponentName(string file)
    {
        return Path.GetFileNameWithoutExtension(file).Replace('.', '_');
    }

    private static string? GetOptional(IReadOnlyDictionary<string, string> map, string key)
    {
        return map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim().Trim('"') : null;
    }

    private static string Unquote(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        if (value.StartsWith("@\"", StringComparison.Ordinal))
            value = value[1..];
        if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            value = value[1..^1];
        return value.ToString().Replace("\\\"", "\"", StringComparison.Ordinal);
    }

    private static bool TryParseBoolean(ReadOnlySpan<char> value, bool defaultValue)
    {
        if (value.IsWhiteSpace())
            return defaultValue;

        value = value.Trim().Trim('"');
        return bool.TryParse(value, out bool result) ? result : defaultValue;
    }

    private static double? TryParseNullableDouble(ReadOnlySpan<char> value)
    {
        if (value.IsWhiteSpace())
            return null;

        value = value.Trim().Trim('"');
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ? result : null;
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(args.Length / 2, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                map[args[i]] = args[i + 1];
                i++;
            }
        }
        return map;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    [GeneratedRegex(@"^\s*@page\s+""[^""]+""", RegexOptions.Multiline)]
    private static partial Regex PageRegex();

    [GeneratedRegex(@"^\s*@attribute\s+\[(?<attribute>[^\]]*Sitemap(?:Attribute)?[^\]]*)\]", RegexOptions.Multiline)]
    private static partial Regex SitemapAttributeRegex();

    [GeneratedRegex(@"@\*.*?\*@", RegexOptions.Singleline)]
    private static partial Regex RazorCommentRegex();
}
