using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Program
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private const int CompilationSettingsFieldCount = 16;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 5)
        {
            throw new ArgumentException(
                "Expected: <project-root> <input-list> <output-directory> <clang-cl-path> <compilation-settings-list>");
        }

        var projectRoot = Path.GetFullPath(args[0]);
        var inputListPath = Path.GetFullPath(args[1]);
        var outputDirectory = Path.GetFullPath(args[2]);
        var clangPath = args[3];
        var compilationSettingsPath = Path.GetFullPath(args[4]);
        var compilationSettings = ReadCompilationSettings(compilationSettingsPath);

        Directory.CreateDirectory(outputDirectory);

        foreach (var inputPath in File.ReadAllLines(inputListPath)
                     .Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var fullInputPath = Path.GetFullPath(inputPath);
            if (!File.Exists(fullInputPath))
            {
                throw new FileNotFoundException("C++ compile input does not exist.", fullInputPath);
            }

            var relativePath = Path.GetRelativePath(projectRoot, fullInputPath);
            if (relativePath.StartsWith("..", StringComparison.Ordinal))
            {
                continue;
            }

            var source = File.ReadAllBytes(fullInputPath);
            var outputPath = Path.GetFullPath(Path.Combine(outputDirectory, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            if (!compilationSettings.TryGetValue(fullInputPath, out var settings))
            {
                throw new InvalidOperationException(
                    $"No evaluated C++ compilation settings were found for '{fullInputPath}' in '{compilationSettingsPath}'.");
            }

            if (IsGeneratedSource(projectRoot, fullInputPath, settings.AutoGen))
            {
                File.WriteAllBytes(outputPath, source);
                continue;
            }

            using var ast = await GetAstAsync(clangPath, fullInputPath, projectRoot, settings);
            var instrumenter = new FunctionEntryInstrumenter(projectRoot, fullInputPath, source);
            instrumenter.Visit(ast.RootElement);

            if (instrumenter.Insertions.Count == 0)
            {
                File.WriteAllBytes(outputPath, source);
                continue;
            }

            var runtimeHeaderPath = Path.Combine(
                Path.GetDirectoryName(outputPath)!,
                "MethodCallLogger.h");
            File.Copy(
                Path.Combine(AppContext.BaseDirectory, "Runtime", "MethodCallLogger.h"),
                runtimeHeaderPath,
                overwrite: true);

            var rewrittenSource = ApplyInsertions(source, instrumenter.Insertions);
            var include = Encoding.UTF8.GetBytes("#include \"MethodCallLogger.h\"" + instrumenter.NewLine);
            var includeOffset = GetLoggerIncludeOffset(source, settings, fullInputPath);
            rewrittenSource = InsertBytes(rewrittenSource, includeOffset, include);

            File.WriteAllBytes(outputPath, rewrittenSource);
        }

        return 0;
    }

    private static Dictionary<string, ClangCompilationSettings> ReadCompilationSettings(string path)
    {
        var settings = new Dictionary<string, ClangCompilationSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path).Where(line => !string.IsNullOrWhiteSpace(line)))
        {
            var fields = line.Split('|');
            if (fields.Length != CompilationSettingsFieldCount)
            {
                throw new InvalidOperationException(
                    $"Invalid compilation settings in '{path}'. Expected {CompilationSettingsFieldCount} pipe-separated fields.");
            }

            var sourcePath = Path.GetFullPath(fields[0]);
            if (!settings.TryAdd(sourcePath, new ClangCompilationSettings(
                    fields[1],
                    fields[2],
                    fields[3],
                    fields[4],
                    fields[5],
                    fields[6],
                    fields[7],
                    fields[8],
                    fields[9],
                    fields[10],
                    fields[11],
                    fields[12],
                    fields[13],
                    fields[14],
                    string.Equals(fields[15], "true", StringComparison.OrdinalIgnoreCase))))
            {
                throw new InvalidOperationException(
                    $"Duplicate compilation settings were provided for '{sourcePath}' in '{path}'.");
            }
        }

        return settings;
    }

    private static async Task<JsonDocument> GetAstAsync(
        string clangPath,
        string sourcePath,
        string projectRoot,
        ClangCompilationSettings settings)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = clangPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in BuildClangArguments(sourcePath, projectRoot, settings))
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException($"Failed to start Clang at '{clangPath}'.");
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var standardOutput = await standardOutputTask;
        var standardError = await standardErrorTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Clang failed to parse '{sourcePath}' (exit code {process.ExitCode}).{Environment.NewLine}{standardError}");
        }

        return JsonDocument.Parse(standardOutput, new JsonDocumentOptions { MaxDepth = 512 });
    }

    private static IEnumerable<string> BuildClangArguments(
        string sourcePath,
        string projectRoot,
        ClangCompilationSettings settings)
    {
        yield return "/nologo";
        yield return settings.CompileAs.Equals("CompileAsC", StringComparison.OrdinalIgnoreCase)
            ? "/TC"
            : "/TP";

        var languageStandard = settings.CompileAs.Equals("CompileAsC", StringComparison.OrdinalIgnoreCase)
            ? settings.LanguageStandardC
            : settings.LanguageStandard;
        if (TryGetClangStandard(languageStandard, out var clangStandard))
        {
            yield return $"/std:{clangStandard}";
        }

        if (settings.UndefineAllPreprocessorDefinitions.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            yield return "/u";
        }

        foreach (var definition in settings.PreprocessorDefinitions
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return "/D";
            yield return definition;
        }

        foreach (var includeDirectory in settings.AdditionalIncludeDirectories
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return "/I";
            yield return Path.GetFullPath(Unquote(includeDirectory), projectRoot);
        }

        foreach (var includeDirectory in settings.IncludePath
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return "/I";
            yield return Path.GetFullPath(Unquote(includeDirectory), projectRoot);
        }

        foreach (var forcedInclude in settings.ForcedIncludeFiles
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return "/FI";
            yield return Path.GetFullPath(Unquote(forcedInclude), projectRoot);
        }

        foreach (var option in ParseCommandLine(settings.AdditionalOptions))
        {
            yield return option;
        }

        if (settings.ConformanceMode.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            yield return "/permissive-";
        }

        if (settings.DisableLanguageExtensions.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            yield return "/Za";
        }

        if (settings.IgnoreStandardIncludePath.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            yield return "/X";
        }

        yield return "-Xclang";
        yield return "-ast-dump=json";
        yield return "/Zs";
        yield return sourcePath;
    }

    private static bool TryGetClangStandard(string value, out string standard)
    {
        standard = string.Empty;
        if (value.StartsWith("stdcpp", StringComparison.OrdinalIgnoreCase))
        {
            standard = "c++" + value["stdcpp".Length..];
            return true;
        }

        if (value.StartsWith("stdc", StringComparison.OrdinalIgnoreCase))
        {
            standard = "c" + value["stdc".Length..];
            return true;
        }

        return false;
    }

    private static IEnumerable<string> ParseCommandLine(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            yield break;
        }

        var argumentVector = CommandLineToArgvW(commandLine, out var argumentCount);
        if (argumentVector == IntPtr.Zero)
        {
            throw new InvalidOperationException(
                $"Could not parse C++ AdditionalOptions. Win32 error: {Marshal.GetLastWin32Error()}.");
        }

        try
        {
            for (var index = 0; index < argumentCount; index++)
            {
                var argument = Marshal.ReadIntPtr(argumentVector, index * IntPtr.Size);
                var value = Marshal.PtrToStringUni(argument);
                if (!string.IsNullOrEmpty(value))
                {
                    yield return value;
                }
            }
        }
        finally
        {
            LocalFree(argumentVector);
        }
    }

    private static string Unquote(string value)
    {
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1]
            : value;
    }

    private static int GetLoggerIncludeOffset(
        byte[] source,
        ClangCompilationSettings settings,
        string sourcePath)
    {
        var bomLength = source.AsSpan().StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        if (settings.PrecompiledHeader is not ("Use" or "Create"))
        {
            return bomLength;
        }

        var precompiledHeader = Unquote(settings.PrecompiledHeaderFile).Replace('/', '\\');
        if (string.IsNullOrWhiteSpace(precompiledHeader))
        {
            throw new InvalidOperationException(
                $"Precompiled-header mode is enabled but no header file was specified for '{sourcePath}'.");
        }

        var isUtf16LittleEndian = source.Length >= 2 && source[0] == 0xFF && source[1] == 0xFE;
        var isUtf16BigEndian = source.Length >= 2 && source[0] == 0xFE && source[1] == 0xFF;
        var textOffset = isUtf16LittleEndian || isUtf16BigEndian
            ? 2
            : bomLength;
        var sourceText = isUtf16LittleEndian
            ? Encoding.Unicode.GetString(source, textOffset, source.Length - textOffset)
            : isUtf16BigEndian
                ? Encoding.BigEndianUnicode.GetString(source, textOffset, source.Length - textOffset)
                : Encoding.Latin1.GetString(source, textOffset, source.Length - textOffset);
        var includePattern = new Regex(
            @"(?m)^[ \t]*\#[ \t]*include[ \t]*[<""](?<header>[^>""]+)[>""][^\r\n]*(?:\r?\n|$)",
            RegexOptions.CultureInvariant);
        var precompiledHeaderFileName = Path.GetFileName(precompiledHeader);

        foreach (Match match in includePattern.Matches(sourceText))
        {
            var includedHeader = match.Groups["header"].Value.Replace('/', '\\');
            if (!includedHeader.Equals(precompiledHeader, StringComparison.OrdinalIgnoreCase)
                && !Path.GetFileName(includedHeader).Equals(
                    precompiledHeaderFileName,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var characterOffset = match.Index + match.Length;
            return textOffset + characterOffset * (isUtf16LittleEndian || isUtf16BigEndian ? 2 : 1);
        }

        var precompiledHeaderIsForced = settings.ForcedIncludeFiles
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Unquote)
            .Any(forcedHeader => Path.GetFileName(forcedHeader.Replace('/', '\\'))
                .Equals(precompiledHeaderFileName, StringComparison.OrdinalIgnoreCase));
        if (precompiledHeaderIsForced)
        {
            return isUtf16LittleEndian || isUtf16BigEndian ? 2 : bomLength;
        }

        throw new InvalidOperationException(
            $"Could not find the precompiled-header include '{precompiledHeader}' in '{sourcePath}'.");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static bool IsGeneratedSource(string projectRoot, string sourcePath, bool isAutoGenerated)
    {
        if (isAutoGenerated)
        {
            return true;
        }

        var relativePath = Path.GetRelativePath(projectRoot, sourcePath);
        if (relativePath.StartsWith("..", StringComparison.Ordinal))
        {
            return true;
        }

        if (relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("obj", StringComparison.OrdinalIgnoreCase)
                         || part.Equals("bin", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var fileName = Path.GetFileName(sourcePath);
        return fileName.EndsWith(".generated.cpp", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".g.cpp", StringComparison.OrdinalIgnoreCase)
               || fileName.EndsWith(".designer.cpp", StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] ApplyInsertions(byte[] source, IReadOnlyCollection<SourceInsertion> insertions)
    {
        var rewritten = source;
        foreach (var insertion in insertions.OrderByDescending(item => item.Offset))
        {
            rewritten = InsertBytes(
                rewritten,
                insertion.Offset,
                Encoding.UTF8.GetBytes(insertion.Text));
        }

        return rewritten;
    }

    private static byte[] InsertBytes(byte[] source, int offset, byte[] insertion)
    {
        if (offset < 0 || offset > source.Length)
        {
            throw new InvalidOperationException($"Invalid insertion offset: {offset}.");
        }

        var result = new byte[source.Length + insertion.Length];
        Buffer.BlockCopy(source, 0, result, 0, offset);
        Buffer.BlockCopy(insertion, 0, result, offset, insertion.Length);
        Buffer.BlockCopy(source, offset, result, offset + insertion.Length, source.Length - offset);
        return result;
    }

    private sealed class FunctionEntryInstrumenter(
        string projectRoot,
        string sourcePath,
        byte[] source)
    {
        private readonly string projectRoot = Path.GetFullPath(projectRoot);
        private readonly string sourcePath = Path.GetFullPath(sourcePath);
        private readonly byte[] source = source;
        private readonly HashSet<int> visitedOffsets = [];

        public List<SourceInsertion> Insertions { get; } = [];

        public string NewLine { get; } = FindNewLine(source);

        public void Visit(JsonElement node)
        {
            string? currentFile = null;
            VisitNode(node, ref currentFile, []);
        }

        private void VisitNode(JsonElement node, ref string? currentFile, List<string> scopes)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            currentFile = GetNodeFile(node) ?? currentFile;
            var kind = GetString(node, "kind");
            var hasScope = TryGetScopeName(node, kind, out var scopeName);
            if (hasScope)
            {
                scopes.Add(scopeName);
            }

            if (IsFunctionDefinition(node, kind)
                && IsSourceFile(currentFile)
                && TryGetBodyOffset(node, out var braceOffset))
            {
                AddFunctionEntry(node, scopes, braceOffset);
            }

            if (node.TryGetProperty("inner", out var inner)
                && inner.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in inner.EnumerateArray())
                {
                    VisitNode(child, ref currentFile, scopes);
                }
            }

            if (hasScope)
            {
                scopes.RemoveAt(scopes.Count - 1);
            }
        }

        private bool IsSourceFile(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return false;
            }

            var fullPath = Path.GetFullPath(filePath, projectRoot);
            return string.Equals(fullPath, sourcePath, StringComparison.OrdinalIgnoreCase)
                   && IsWithinProject(fullPath);
        }

        private bool IsWithinProject(string filePath)
        {
            var relativePath = Path.GetRelativePath(projectRoot, filePath);
            return !relativePath.StartsWith("..", StringComparison.Ordinal);
        }

        private void AddFunctionEntry(JsonElement node, IReadOnlyList<string> scopes, int braceOffset)
        {
            if (!visitedOffsets.Add(braceOffset))
            {
                return;
            }

            var functionName = GetString(node, "name");
            if (string.IsNullOrWhiteSpace(functionName))
            {
                return;
            }

            var signature = node.TryGetProperty("type", out var type)
                            && type.ValueKind == JsonValueKind.Object
                            && type.TryGetProperty("qualType", out var qualType)
                ? qualType.GetString()
                : null;
            var labelParts = scopes.Append(functionName);
            var label = $"{Path.GetFileName(sourcePath)}: {string.Join("::", labelParts)}";
            if (!string.IsNullOrWhiteSpace(signature))
            {
                label += " " + signature;
            }

            var indent = GetIndentation(braceOffset) + "    ";
            var statement = $"{NewLine}{indent}::method_call_weaver::Write({ToWideStringLiteral(label)});";
            Insertions.Add(new SourceInsertion(braceOffset + 1, statement));
        }

        private string GetIndentation(int offset)
        {
            var lineStart = offset;
            while (lineStart > 0 && source[lineStart - 1] != (byte)'\n')
            {
                lineStart--;
            }

            var cursor = lineStart;
            while (cursor < offset && (source[cursor] == (byte)' ' || source[cursor] == (byte)'\t'))
            {
                cursor++;
            }

            return Encoding.UTF8.GetString(source, lineStart, cursor - lineStart);
        }

        private static bool IsFunctionDefinition(JsonElement node, string? kind)
        {
            if (kind is not ("FunctionDecl"
                or "CXXMethodDecl"
                or "CXXConstructorDecl"
                or "CXXDestructorDecl"
                or "CXXConversionDecl"))
            {
                return false;
            }

            if (node.TryGetProperty("isImplicit", out var isImplicit)
                && isImplicit.ValueKind == JsonValueKind.True)
            {
                return false;
            }

            return node.TryGetProperty("inner", out var inner)
                   && inner.ValueKind == JsonValueKind.Array
                   && inner.EnumerateArray().Any(child => child.ValueKind == JsonValueKind.Object
                       && GetString(child, "kind") == "CompoundStmt");
        }

        private bool TryGetBodyOffset(JsonElement node, out int braceOffset)
        {
            braceOffset = -1;
            if (!node.TryGetProperty("inner", out var inner)
                || inner.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var body = inner.EnumerateArray()
                .FirstOrDefault(child => child.ValueKind == JsonValueKind.Object
                                         && GetString(child, "kind") == "CompoundStmt");
            if (body.ValueKind != JsonValueKind.Object
                || !body.TryGetProperty("range", out var range)
                || !range.TryGetProperty("begin", out var begin)
                || HasMacroLocation(begin)
                || !begin.TryGetProperty("offset", out var offset)
                || !offset.TryGetInt32(out braceOffset))
            {
                return false;
            }

            if (braceOffset < 0 || braceOffset >= source.Length || source[braceOffset] != (byte)'{')
            {
                throw new InvalidOperationException(
                    $"Clang returned an invalid function-body location in '{sourcePath}' at byte {braceOffset}.");
            }

            return true;
        }

        private static bool HasMacroLocation(JsonElement location)
        {
            return location.TryGetProperty("spellingLoc", out _)
                   || location.TryGetProperty("expansionLoc", out _);
        }

        private static string? GetNodeFile(JsonElement node)
        {
            if (node.TryGetProperty("loc", out var location))
            {
                var file = GetLocationFile(location);
                if (file is not null)
                {
                    return file;
                }
            }

            if (node.TryGetProperty("range", out var range)
                && range.TryGetProperty("begin", out var begin))
            {
                return GetLocationFile(begin);
            }

            return null;
        }

        private static string? GetLocationFile(JsonElement location)
        {
            if (location.TryGetProperty("file", out var file)
                && file.ValueKind == JsonValueKind.String)
            {
                return file.GetString();
            }

            if (location.TryGetProperty("spellingLoc", out var spelling))
            {
                return GetLocationFile(spelling);
            }

            if (location.TryGetProperty("expansionLoc", out var expansion))
            {
                return GetLocationFile(expansion);
            }

            return null;
        }

        private static bool TryGetScopeName(JsonElement node, string? kind, out string name)
        {
            name = string.Empty;
            if (kind is not ("NamespaceDecl" or "CXXRecordDecl" or "RecordDecl")
                || !node.TryGetProperty("name", out var property)
                || property.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            name = property.GetString()!;
            return !string.IsNullOrWhiteSpace(name);
        }

        private static string ToWideStringLiteral(string value)
        {
            var builder = new StringBuilder("L\"");
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                switch (character)
                {
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (char.IsHighSurrogate(character)
                            && index + 1 < value.Length
                            && char.IsLowSurrogate(value[index + 1]))
                        {
                            var codePoint = char.ConvertToUtf32(character, value[++index]);
                            builder.Append("\\U").Append(codePoint.ToString("X8"));
                        }
                        else if (character > 0x7E || char.IsControl(character))
                        {
                            builder.Append("\\u").Append(((int)character).ToString("X4"));
                        }
                        else
                        {
                            builder.Append(character);
                        }

                        break;
                }
            }

            return builder.Append('"').ToString();
        }

        private static string FindNewLine(byte[] source)
        {
            for (var index = 0; index < source.Length; index++)
            {
                if (source[index] == (byte)'\n')
                {
                    return index > 0 && source[index - 1] == (byte)'\r' ? "\r\n" : "\n";
                }
            }

            return Environment.NewLine;
        }

        private static string? GetString(JsonElement node, string propertyName)
        {
            return node.TryGetProperty(propertyName, out var property)
                   && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
        }
    }

    private sealed record SourceInsertion(int Offset, string Text);

    private sealed record ClangCompilationSettings(
        string LanguageStandard,
        string LanguageStandardC,
        string PreprocessorDefinitions,
        string AdditionalIncludeDirectories,
        string IncludePath,
        string ForcedIncludeFiles,
        string AdditionalOptions,
        string CompileAs,
        string ConformanceMode,
        string DisableLanguageExtensions,
        string IgnoreStandardIncludePath,
        string UndefineAllPreprocessorDefinitions,
        string PrecompiledHeader,
        string PrecompiledHeaderFile,
        bool AutoGen);
}
