using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace SpaceBattle.Core;

public interface IPlayerProgram
{
    IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot);
}

public interface IPlayerProgramSession : IPlayerProgram, IDisposable;

public sealed record ProgramLaunchResult(
    bool Succeeded,
    IPlayerProgramSession? Session,
    IReadOnlyList<string> Errors)
{
    public static ProgramLaunchResult Success(IPlayerProgramSession session) =>
        new(true, session, []);

    public static ProgramLaunchResult Failure(IReadOnlyList<string> errors) =>
        new(false, null, errors);
}

public interface IProgramRuntime
{
    IReadOnlySet<string> SupportedLanguages { get; }
    ProgramLaunchResult Launch(string language, string sourceCode);
}

public sealed class CSharpProgramRuntime : IProgramRuntime
{
    public const string DefaultLanguage = "C#/.NET";

    private static readonly HashSet<string> Languages = new(StringComparer.OrdinalIgnoreCase) { DefaultLanguage };
    private static readonly MetadataReference[] MetadataReferences = LoadReferences();

    public IReadOnlySet<string> SupportedLanguages => Languages;

    public ProgramLaunchResult Launch(string language, string sourceCode)
    {
        if (!Languages.Contains(language))
            return ProgramLaunchResult.Failure([$"Unsupported language '{language}'. Supported language: {DefaultLanguage}."]);

        if (string.IsNullOrWhiteSpace(sourceCode))
            return ProgramLaunchResult.Failure(["Program source code cannot be empty."]);

        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        var compilation = CSharpCompilation.Create(
            assemblyName: $"PlayerProgram_{Guid.NewGuid():N}",
            syntaxTrees: [syntaxTree],
            references: MetadataReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
        {
            var errors = emit.Diagnostics
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.ToString())
                .ToArray();
            return ProgramLaunchResult.Failure(errors);
        }

        stream.Position = 0;
        var context = new IsolatedProgramLoadContext();
        try
        {
            var assembly = context.LoadFromStream(stream);
            var programType = assembly.GetTypes().FirstOrDefault(IsValidProgramType);
            if (programType is null)
            {
                context.Unload();
                return ProgramLaunchResult.Failure(
                    ["Program must declare a concrete class implementing IPlayerProgram with a public parameterless constructor."]);
            }

            var instance = (IPlayerProgram)Activator.CreateInstance(programType)!;
            return ProgramLaunchResult.Success(new LoadedProgramSession(context, instance));
        }
        catch (TargetInvocationException error)
        {
            context.Unload();
            return ProgramLaunchResult.Failure([$"Program failed to start: {error.InnerException!.Message}"]);
        }
    }

    private static bool IsValidProgramType(Type type) =>
        !type.IsAbstract
        && typeof(IPlayerProgram).IsAssignableFrom(type)
        && type.GetConstructor(Type.EmptyTypes) is not null;

    private static MetadataReference[] LoadReferences()
    {
        var trustedAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return trustedAssemblies
            .Append(typeof(Battle).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToArray();
    }

    private sealed class IsolatedProgramLoadContext() : AssemblyLoadContext(isCollectible: true);

    private sealed class LoadedProgramSession(IsolatedProgramLoadContext context, IPlayerProgram program)
        : IPlayerProgramSession
    {
        public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) =>
            program.DecideOrders(playerId, snapshot);

        public void Dispose() => context.Unload();
    }
}
