using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 4)
        {
            throw new ArgumentException(
                "Expected: <project-root> <input-list> <output-directory> <output-list>");
        }

        var projectRoot = Path.GetFullPath(args[0]);
        var inputListPath = Path.GetFullPath(args[1]);
        var outputDirectory = Path.GetFullPath(args[2]);
        var outputListPath = Path.GetFullPath(args[3]);

        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(outputListPath)!);

        var outputFiles = new List<string>();
        var interopOutputPath = Path.Combine(outputDirectory, "MethodCallWeaverWindowInterop.generated.cs");
        File.WriteAllText(
            interopOutputPath,
            CreateWindowInteropSource(),
            new UTF8Encoding(false));

        foreach (var inputPath in File.ReadAllLines(inputListPath)
                     .Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var fullInputPath = Path.GetFullPath(inputPath);
            if (!File.Exists(fullInputPath) || IsGeneratedSource(projectRoot, fullInputPath))
            {
                outputFiles.Add(fullInputPath);
                continue;
            }

            var source = File.ReadAllText(fullInputPath);
            var syntaxTree = CSharpSyntaxTree.ParseText(
                source,
                new CSharpParseOptions(LanguageVersion.Latest),
                fullInputPath);

            var parseErrors = syntaxTree.GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .ToArray();
            if (parseErrors.Length > 0)
            {
                var details = string.Join(
                    Environment.NewLine,
                    parseErrors.Select(error => error.ToString()));
                throw new InvalidOperationException(
                    $"Failed to parse '{fullInputPath}':{Environment.NewLine}{details}");
            }

            var root = syntaxTree.GetRoot();
            var instrumenter = new MethodEntryInstrumenter();
            var rewrittenRoot = instrumenter.Visit(root);
            if (!instrumenter.Changed)
            {
                outputFiles.Add(fullInputPath);
                continue;
            }

            var relativePath = Path.GetRelativePath(projectRoot, fullInputPath);
            var outputPath = Path.GetFullPath(Path.Combine(outputDirectory, relativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, rewrittenRoot!.ToFullString(), new UTF8Encoding(false));
            outputFiles.Add(outputPath);
        }

        outputFiles.Add(interopOutputPath);
        File.WriteAllLines(outputListPath, outputFiles, new UTF8Encoding(false));
        return 0;
    }

    private static string CreateWindowInteropSource()
    {
        return """
            #nullable enable
            using System.Runtime.InteropServices;

            internal static class MethodCallWeaverGeneratedWindowInterop
            {
                private const int WM_COPYDATA = 0x004A;
                private const string WindowTitle =
                    "2B8B01E9-5CB0-4C20-905D-CBE22D1C0672_MethodDisplayGui";

                [StructLayout(LayoutKind.Sequential)]
                private struct COPYDATASTRUCT
                {
                    public nuint dwData;
                    public uint cbData;
                    public nint lpData;
                }

                [DllImport("user32.dll", CharSet = CharSet.Unicode)]
                private static extern nint FindWindow(string? lpClassName, string lpWindowName);

                [DllImport("user32.dll")]
                private static extern nint SendMessage(
                    nint hWnd,
                    int msg,
                    nint wParam,
                    nint lParam);

                public static void Send(string message)
                {
                    var windowHandle = FindWindow(null, WindowTitle);
                    if (windowHandle == nint.Zero)
                    {
                        return;
                    }

                    var buffer = Marshal.StringToHGlobalUni(message);
                    var byteCount = checked((uint)((message.Length + 1) * sizeof(char)));
                    var copyData = new COPYDATASTRUCT
                    {
                        dwData = 0,
                        cbData = byteCount,
                        lpData = buffer
                    };

                    var copyDataHandle = Marshal.AllocHGlobal(Marshal.SizeOf<COPYDATASTRUCT>());
                    try
                    {
                        Marshal.StructureToPtr(copyData, copyDataHandle, false);
                        SendMessage(windowHandle, WM_COPYDATA, nint.Zero, copyDataHandle);
                    }
                    finally
                    {
                        Marshal.DestroyStructure<COPYDATASTRUCT>(copyDataHandle);
                        Marshal.FreeHGlobal(copyDataHandle);
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
            """;
    }

    private static bool IsGeneratedSource(string projectRoot, string sourcePath)
    {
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
        if (fileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        using var reader = File.OpenText(sourcePath);
        var header = new char[1024];
        var read = reader.ReadBlock(header, 0, header.Length);
        return new string(header, 0, read).Contains(
            "<auto-generated",
            StringComparison.OrdinalIgnoreCase);
    }

    private sealed class MethodEntryInstrumenter : CSharpSyntaxRewriter
    {
        public bool Changed { get; private set; }

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
            var label = GetMethodLabel(visited, visited.Identifier.ValueText);

            if (visited.Body is not null)
            {
                Changed = true;
                return visited.WithBody(AddLogStatement(visited.Body, label));
            }

            if (visited.ExpressionBody is not null)
            {
                Changed = true;
                var expression = visited.ExpressionBody.Expression;
                var isAsync = visited.Modifiers.Any(SyntaxKind.AsyncKeyword);
                var hasNoResult = visited.ReturnType is PredefinedTypeSyntax predefined
                                  && predefined.Keyword.IsKind(SyntaxKind.VoidKeyword);
                hasNoResult |= isAsync && IsNonGenericTask(visited.ReturnType);
                var statement = hasNoResult
                    ? (StatementSyntax)SyntaxFactory.ExpressionStatement(expression)
                    : SyntaxFactory.ReturnStatement(expression);

                return visited.WithBody(CreateExpressionBody(label, statement))
                    .WithExpressionBody(null)
                    .WithSemicolonToken(default);
            }

            return visited;
        }

        public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            var visited = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
            if (visited.Body is null)
            {
                return visited;
            }

            Changed = true;
            return visited.WithBody(AddLogStatement(
                visited.Body,
                GetMethodLabel(visited, ".ctor")));
        }

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            var visited = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
            var label = GetMethodLabel(visited, visited.Identifier.ValueText);

            if (visited.Body is not null)
            {
                Changed = true;
                return visited.WithBody(AddLogStatement(visited.Body, label));
            }

            if (visited.ExpressionBody is not null)
            {
                Changed = true;
                var expression = visited.ExpressionBody.Expression;
                var isAsync = visited.Modifiers.Any(SyntaxKind.AsyncKeyword);
                var hasNoResult = visited.ReturnType is PredefinedTypeSyntax predefined
                                  && predefined.Keyword.IsKind(SyntaxKind.VoidKeyword);
                hasNoResult |= isAsync && IsNonGenericTask(visited.ReturnType);
                var statement = hasNoResult
                    ? (StatementSyntax)SyntaxFactory.ExpressionStatement(expression)
                    : SyntaxFactory.ReturnStatement(expression);

                return visited.WithBody(CreateExpressionBody(label, statement))
                    .WithExpressionBody(null)
                    .WithSemicolonToken(default);
            }

            return visited;
        }

        private static BlockSyntax AddLogStatement(BlockSyntax body, string label)
        {
            var sourceText = body.SyntaxTree.GetText();
            var newLine = sourceText.ToString().Contains("\r\n", StringComparison.Ordinal)
                ? "\r\n"
                : "\n";

            if (body.Statements.Count > 0)
            {
                var firstStatement = body.Statements[0];
                var originalLeadingTrivia = firstStatement.GetLeadingTrivia();
                var line = sourceText.Lines.GetLineFromPosition(firstStatement.SpanStart);
                var prefix = line.ToString()[..Math.Min(
                    line.ToString().Length,
                    firstStatement.SpanStart - line.Start)];
                var indentation = new string(prefix.TakeWhile(char.IsWhiteSpace).ToArray());
                var openBraceHasLineBreak = body.OpenBraceToken.TrailingTrivia.Any(
                    trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia));
                var nextStatementTrivia = SyntaxFactory.TriviaList(
                    SyntaxFactory.EndOfLine(newLine),
                    SyntaxFactory.Whitespace(indentation));

                var hasDirective = originalLeadingTrivia.Any(trivia => trivia.IsDirective);
                var logTrivia = hasDirective
                    ? openBraceHasLineBreak
                        ? SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(indentation))
                        : nextStatementTrivia
                    : openBraceHasLineBreak
                        ? originalLeadingTrivia
                        : nextStatementTrivia;
                var logStatement = CreateLogStatement(label).WithLeadingTrivia(logTrivia);
                if (hasDirective)
                {
                    return body.WithStatements(body.Statements.Insert(0, logStatement));
                }

                var updatedFirstStatement = firstStatement.WithLeadingTrivia(nextStatementTrivia);

                return body.WithStatements(
                    body.Statements
                        .Replace(firstStatement, updatedFirstStatement)
                        .Insert(0, logStatement));
            }

            var openBraceLine = sourceText.Lines.GetLineFromPosition(body.OpenBraceToken.SpanStart);
            var openBracePrefix = openBraceLine.ToString()[..Math.Min(
                openBraceLine.ToString().Length,
                body.OpenBraceToken.SpanStart - openBraceLine.Start)];
            var baseIndentation = new string(openBracePrefix.TakeWhile(char.IsWhiteSpace).ToArray());
            var bodyIndentation = baseIndentation + "    ";
            var emptyBodyTrivia = body.OpenBraceToken.TrailingTrivia.Any(
                trivia => trivia.IsKind(SyntaxKind.EndOfLineTrivia))
                ? SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(bodyIndentation))
                : SyntaxFactory.TriviaList(
                    SyntaxFactory.EndOfLine(newLine),
                    SyntaxFactory.Whitespace(bodyIndentation));
            var emptyBodyLog = CreateLogStatement(label).WithLeadingTrivia(emptyBodyTrivia);
            return body.WithStatements(SyntaxFactory.SingletonList(emptyBodyLog));
        }

        private static BlockSyntax CreateExpressionBody(string label, StatementSyntax statement)
        {
            return SyntaxFactory.Block(
                CreateLogStatement(label),
                statement);
        }

        private static StatementSyntax CreateLogStatement(string label)
        {
            var message = SymbolDisplay.FormatLiteral(label, quote: true);
            return SyntaxFactory.ParseStatement(
                $$"""
                {
                    var __methodCallWeaverProcessName = global::System.IO.Path.GetFileName(global::System.Environment.ProcessPath);
                    if (!__methodCallWeaverProcessName.EndsWith(".exe", global::System.StringComparison.OrdinalIgnoreCase))
                    {
                        __methodCallWeaverProcessName += ".exe";
                    }
                    var __methodCallWeaverMethodLabel = {{message}};
                    var __methodCallWeaverMessage = global::System.DateTime.Now.ToString("HH:mm:ss.fff", global::System.Globalization.CultureInfo.InvariantCulture) + " " + __methodCallWeaverProcessName + " " + __methodCallWeaverMethodLabel;
                    global::System.Diagnostics.Debug.WriteLine(__methodCallWeaverMessage);
                    global::MethodCallWeaverGeneratedWindowInterop.Send(__methodCallWeaverProcessName + " " + __methodCallWeaverMethodLabel);
                    var __methodCallWeaverDesktop = global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.DesktopDirectory);
                    if (global::System.String.IsNullOrEmpty(__methodCallWeaverDesktop)) throw new global::System.InvalidOperationException("Could not determine the desktop directory.");
                    var __methodCallWeaverLogDirectory = global::System.IO.Path.Combine(__methodCallWeaverDesktop, "Log");
                    global::System.IO.Directory.CreateDirectory(__methodCallWeaverLogDirectory);
                    var __methodCallWeaverLogPath = global::System.IO.Path.Combine(__methodCallWeaverLogDirectory, "MethodExecuteLog.log");
                    using (var __methodCallWeaverMutex = new global::System.Threading.Mutex(false, "AddLogsToMethod.MethodExecuteLog"))
                    {
                        var __methodCallWeaverLockTaken = false;
                        try
                        {
                            try
                            {
                                __methodCallWeaverLockTaken = __methodCallWeaverMutex.WaitOne();
                            }
                            catch (global::System.Threading.AbandonedMutexException)
                            {
                                __methodCallWeaverLockTaken = true;
                            }

                            global::System.IO.File.AppendAllText(__methodCallWeaverLogPath, __methodCallWeaverMessage + global::System.Environment.NewLine);
                        }
                        finally
                        {
                            if (__methodCallWeaverLockTaken) __methodCallWeaverMutex.ReleaseMutex();
                        }
                    }
                }
                """);
        }

        private static bool IsNonGenericTask(TypeSyntax returnType)
        {
            var typeName = returnType.ToString().Replace("global::", string.Empty);
            return typeName is "Task"
                   or "System.Threading.Tasks.Task"
                   or "ValueTask"
                   or "System.Threading.Tasks.ValueTask";
        }

        private static string GetMethodLabel(SyntaxNode method, string methodName)
        {
            var namespaceName = string.Join(
                ".",
                method.Ancestors()
                    .OfType<BaseNamespaceDeclarationSyntax>()
                    .Reverse()
                    .Select(declaration => declaration.Name.ToString()));
            var typeName = string.Join(
                ".",
                method.Ancestors()
                    .OfType<TypeDeclarationSyntax>()
                    .Reverse()
                    .Select(declaration => declaration.Identifier.ValueText));

            return string.Join(
                ".",
                new[] { namespaceName, typeName, methodName }
                    .Where(part => !string.IsNullOrEmpty(part)));
        }
    }
}
