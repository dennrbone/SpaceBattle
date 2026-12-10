namespace SpaceBattle.Core;

public interface IProgramRuntime
{
    IReadOnlySet<string> SupportedLanguages { get; }
    ProgramLaunchResult Launch(string language, string sourceCode);
}
