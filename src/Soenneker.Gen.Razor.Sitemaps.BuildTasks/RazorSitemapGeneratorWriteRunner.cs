using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
                await AddSourceLastModified(entries, projectDir, cancellationToken);
            }
            else
            {
                entries = await DiscoverFromRazorFiles(projectDir, includeUnannotatedPages, cancellationToken);
            }

            entries = entries.Where(entry => !entry.Metadata.Exclude)
                             .GroupBy(entry => NormalizeUrl(entry.Metadata.Url ?? entry.Route), StringComparer.Ordinal)
                             .Select(group =>
                             {
                                 SitemapEntry selected = group.OrderByDescending(entry => entry.Metadata.HasAnyValue).First();
                                 return selected with { Route = NormalizeUrl(selected.Metadata.Url ?? selected.Route) };
                             })
                             .OrderBy(entry => entry.Route, StringComparer.Ordinal)
                             .ToList();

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

    private async ValueTask<List<SitemapEntry>> DiscoverFromRazorFiles(string projectDir, bool includeUnannotatedPages, CancellationToken cancellationToken)
    {
        var entries = new List<SitemapEntry>();
        List<string> files = await _directoryUtil.GetFilesByExtension(projectDir, ".razor", recursive: true, cancellationToken);

        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsExcludedPath(file))
                continue;

            string content = await _fileUtil.Read(file, log: false, cancellationToken);
            if (content.Contains("@*", StringComparison.Ordinal))
                content = RazorCommentRegex().Replace(content, string.Empty);
            if (!content.Contains("@page", StringComparison.Ordinal))
                continue;
            MatchCollection routeMatches = PageRegex().Matches(content);
            if (routeMatches.Count == 0)
                continue;

            SitemapMetadata metadata = ParseRazorSitemapAttribute(content);
            if (!includeUnannotatedPages && !metadata.HasAnyValue)
                continue;

            string? sourceLastModified = await GetSourceLastModified(file, cancellationToken);
            string componentName = GetComponentName(projectDir, file);
            foreach (Match routeMatch in routeMatches)
            {
                string route = routeMatch.Groups["route"].Value.Trim();
                if (ShouldIncludeRoute(route, componentName, metadata))
                    entries.Add(new SitemapEntry(route, metadata, componentName, sourceLastModified));
            }
        }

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

        return ParseAttributeText(match.Groups["attribute"].Value);
    }

    private static SitemapMetadata ParseAttributeText(string attributeText)
    {
        string arguments = attributeText;
        int open = arguments.IndexOf('(');
        int close = arguments.LastIndexOf(')');
        if (open >= 0 && close > open)
            arguments = arguments.Substring(open + 1, close - open - 1);

        var metadata = new SitemapMetadata();

        foreach (string assignment in SplitAttributeArguments(arguments))
        {
            int equalsIndex = assignment.IndexOf('=');
            if (equalsIndex <= 0)
                continue;

            string key = assignment.Substring(0, equalsIndex).Trim();
            string value = assignment.Substring(equalsIndex + 1).Trim();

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

    private static IEnumerable<string> SplitAttributeArguments(string arguments)
    {
        var result = new List<string>();
        var builder = new StringBuilder();
        var inString = false;

        foreach (char c in arguments)
        {
            if (c == '"')
                inString = !inString;

            if (c == ',' && !inString)
            {
                AddCurrent(builder, result);
                continue;
            }

            builder.Append(c);
        }

        AddCurrent(builder, result);
        return result;

        static void AddCurrent(StringBuilder builder, List<string> result)
        {
            string value = builder.ToString().Trim();
            if (value.Length > 0)
                result.Add(value);
            builder.Clear();
        }
    }

    private async ValueTask AddSourceLastModified(List<SitemapEntry> entries, string projectDir, CancellationToken cancellationToken)
    {
        var componentNames = entries.Where(entry => entry.Metadata.LastModified is null)
                                    .Select(entry => entry.ComponentName)
                                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (componentNames.Count == 0)
            return;

        List<string> files = await _directoryUtil.GetFilesByExtension(projectDir, ".razor", recursive: true, cancellationToken);
        var lastModifiedByComponent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (IsExcludedPath(file))
                continue;

            string componentName = GetComponentName(projectDir, file);
            if (!componentNames.Contains(componentName))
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

            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                TypeDefinition type = reader.GetTypeDefinition(handle);
                string componentName = reader.GetString(type.Name);
                var routes = new List<string>();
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

                if (!includeUnannotatedPages && !metadata.HasAnyValue)
                    continue;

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
            return reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
        }

        if (typeHandle.Kind == HandleKind.TypeDefinition)
        {
            TypeDefinition type = reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle);
            return reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
        }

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
            Async = true,
            Encoding = new UTF8Encoding(false),
            Indent = true
        };

        using MemoryStream stream = await _memoryStreamUtil.Get(cancellationToken);
        await using var writer = XmlWriter.Create(stream, settings);
        await writer.WriteStartDocumentAsync();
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

            await writer.WriteEndElementAsync();
        }

        await writer.WriteEndElementAsync();
        await writer.WriteEndDocumentAsync();
        await writer.FlushAsync();

        byte[] content = stream.ToArray();
        if (await _fileUtil.Exists(outputPath, cancellationToken))
        {
            byte[] existingContent = await _fileUtil.ReadToBytes(outputPath, log: false, cancellationToken);
            if (existingContent.AsSpan().SequenceEqual(content))
                return false;
        }

        await _fileUtil.WriteAtomically(outputPath, content, log: false, cancellationToken);

        return true;
    }

    private static string BuildLocation(string baseUrl, string route)
    {
        route = NormalizeUrl(route);

        if (!route.StartsWith('/') && Uri.TryCreate(route, UriKind.Absolute, out Uri? absolute))
            return ValidateSitemapUri(absolute, route);

        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException($"RazorSitemapBaseUrl is required for relative route '{route}'.");

        string combined = baseUrl.TrimEnd('/') + "/" + route.TrimStart('/');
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
        if (Uri.TryCreate(url, UriKind.Absolute, out _))
            return url;

        return url.StartsWith('/') ? url : "/" + url;
    }

    private static bool ShouldIncludeRoute(string? route, string componentName, SitemapMetadata metadata)
    {
        if (string.IsNullOrWhiteSpace(route))
            return false;

        if (metadata.Url is null && (route.Contains('{', StringComparison.Ordinal) || route.Contains('*', StringComparison.Ordinal)))
            return false;

        return metadata.HasAnyValue || (!IsDefaultExcludedComponent(componentName) && !IsDefaultExcludedRoute(route));
    }

    private static bool IsDefaultExcludedComponent(string componentName)
    {
        string name = componentName.TrimStart('_');
        return name.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("NotFound", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("404", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Layout", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Imports", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDefaultExcludedRoute(string route)
    {
        string normalized = NormalizeUrl(route).Trim('/').ToLowerInvariant();
        return normalized.Length == 0
            ? false
            : normalized == "error" || normalized == "not-found" || normalized == "notfound" || normalized == "404";
    }

    private static bool IsExcludedPath(string path)
    {
        ReadOnlySpan<char> remaining = path.AsSpan();
        foreach (Range range in remaining.SplitAny("/\\"))
        {
            ReadOnlySpan<char> segment = remaining[range];
            if (segment.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string GetComponentName(string projectDir, string file)
    {
        string relative = Path.GetRelativePath(projectDir, file);
        string name = Path.GetFileNameWithoutExtension(relative);
        return name.Replace(".", "_", StringComparison.Ordinal);
    }

    private static string? GetOptional(IReadOnlyDictionary<string, string> map, string key)
    {
        return map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim().Trim('"') : null;
    }

    private static string? Unquote(string value)
    {
        value = value.Trim();
        if (value.StartsWith("@\"", StringComparison.Ordinal))
            value = value.Substring(1);
        if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            value = value.Substring(1, value.Length - 2);
        return value.Replace("\\\"", "\"", StringComparison.Ordinal);
    }

    private static bool TryParseBoolean(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        value = value.Trim().Trim('"');
        return bool.TryParse(value, out bool result) ? result : defaultValue;
    }

    private static double? TryParseNullableDouble(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        value = value.Trim().Trim('"');
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ? result : null;
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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

    [GeneratedRegex(@"^\s*@page\s+""(?<route>[^""]+)""", RegexOptions.Multiline)]
    private static partial Regex PageRegex();

    [GeneratedRegex(@"^\s*@attribute\s+\[(?<attribute>[^\]]*Sitemap(?:Attribute)?[^\]]*)\]", RegexOptions.Multiline)]
    private static partial Regex SitemapAttributeRegex();

    [GeneratedRegex(@"@\*.*?\*@", RegexOptions.Singleline)]
    private static partial Regex RazorCommentRegex();
}
