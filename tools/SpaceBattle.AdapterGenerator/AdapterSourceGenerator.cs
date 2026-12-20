using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace SpaceBattle.AdapterGenerator;

[Generator]
public sealed class AdapterSourceGenerator : IIncrementalGenerator
{
    private const string GenerateAdapterAttributeName = "SpaceBattle.Core.GenerateAdapterAttribute";
    private const string GenerateCommandAttributeName = "SpaceBattle.Core.GenerateCommandAttribute";
    private const string CommandParameterAttributeName = "SpaceBattle.Core.CommandParameterAttribute";
    private const string CompatibleRuleAttributeName = "SpaceBattle.Core.CompatibleRuleAttribute";
    private const string ComputedAttributeName = "SpaceBattle.Core.ComputedAttribute";
    private const string DependencyAttributeName = "SpaceBattle.Core.DependencyAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var adapters = context.SyntaxProvider.ForAttributeWithMetadataName(
            GenerateAdapterAttributeName,
            static (_, _) => true,
            static (syntax, _) => (INamedTypeSymbol)syntax.TargetSymbol);

        var commands = context.SyntaxProvider.ForAttributeWithMetadataName(
            GenerateCommandAttributeName,
            static (_, _) => true,
            static (syntax, _) => (INamedTypeSymbol)syntax.TargetSymbol);

        var input = context.CompilationProvider
            .Combine(adapters.Collect())
            .Combine(commands.Collect());

        context.RegisterSourceOutput(input, static (output, data) =>
            Generate(output, data.Left.Left, data.Left.Right, data.Right));
    }

    private static void Generate(
        SourceProductionContext output,
        Compilation compilation,
        ImmutableArray<INamedTypeSymbol> adapters,
        ImmutableArray<INamedTypeSymbol> commands)
    {
        var dependencies = compilation.Assembly.GetAttributes()
            .Where(static attribute => attribute.AttributeClass!.ToDisplayString() == DependencyAttributeName)
            .Select(static attribute => (
                Contract: (INamedTypeSymbol)attribute.ConstructorArguments[0].Value!,
                PropertyName: (string)attribute.ConstructorArguments[1].Value!,
                Strategy: (INamedTypeSymbol)attribute.ConstructorArguments[2].Value!))
            .OrderBy(static dep => $"{dep.Contract.Name}.{dep.PropertyName}", StringComparer.Ordinal)
            .ToArray();

        if (adapters.Length + commands.Length + dependencies.Length == 0)
            return;

        var registrations = new StringBuilder();
        foreach (var contract in adapters.OrderBy(static symbol => symbol.ToDisplayString(), StringComparer.Ordinal))
            registrations.Append(GenerateAdapter(output, compilation, contract));

        for (var i = 0; i < dependencies.Length; i++)
        {
            var (contract, propertyName, strategy) = dependencies[i];
            var strategyType = strategy.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var key = $"{contract.Name}.{propertyName}";
            registrations.AppendLine(SourceTemplates.RenderDependencyRegistration(i, strategyType, key));
        }

        foreach (var command in commands.OrderBy(static symbol => symbol.ToDisplayString(), StringComparer.Ordinal))
            registrations.Append(GenerateCommandRegistration(command));

        var registrationNamespace = compilation.AssemblyName!;
        output.AddSource("GeneratedRegistrations.g.cs",
            SourceTemplates.RenderRegistrations(registrationNamespace, registrations.ToString().TrimEnd()));
    }

    private static string GenerateAdapter(
        SourceProductionContext output,
        Compilation compilation,
        INamedTypeSymbol contract)
    {
        var ns = contract.ContainingNamespace.ToDisplayString();
        var stem = GetStem(contract.Name);
        var contractType = contract.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var factoryInterfaceName = $"I{stem}AdapterFactory";
        var existingFactory = compilation.GetTypeByMetadataName($"{ns}.{factoryInterfaceName}");

        var properties = new StringBuilder();
        var registrations = new StringBuilder();
        registrations.AppendLine(SourceTemplates.RenderFactoryRegistration(ns, stem, contract.Name));

        foreach (var property in contract.GetMembers().OfType<IPropertySymbol>())
        {
            var key = $"{contract.Name}.{property.Name}";
            var type = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var writable = property.SetMethod is not null;
            SourceTemplates.AppendProperty(properties, type, property.Name, key, writable);

            if (HasAttribute(property, ComputedAttributeName))
                continue;

            registrations.AppendLine(SourceTemplates.RenderGetterRegistration(property.Name, key));
            if (writable)
                registrations.AppendLine(SourceTemplates.RenderSetterRegistration(property.Name, key));
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Namespace"] = ns,
            ["Stem"] = stem,
            ["FactoryInterfaceName"] = factoryInterfaceName,
            ["Accessibility"] = contract.DeclaredAccessibility == Accessibility.Public ? "public" : "internal",
            ["ContractType"] = contractType,
            ["Properties"] = properties.ToString().TrimEnd()
        };

        if (existingFactory is null)
            output.AddSource($"{factoryInterfaceName}.g.cs", SourceTemplates.RenderResource("AdapterFactoryInterface.txt", values));

        output.AddSource($"{stem}Adapter.g.cs", SourceTemplates.RenderResource("Adapter.txt", values));
        output.AddSource($"{stem}AdapterFactory.g.cs", SourceTemplates.RenderResource("AdapterFactory.txt", values));

        return registrations.ToString();
    }

    private static string GenerateCommandRegistration(INamedTypeSymbol command)
    {
        var commandType = command.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var constructor = command.InstanceConstructors[0];
        var argIndex = 0;
        var arguments = new List<string>();
        var argumentTypes = new List<string>();
        var dependencies = new List<string>();
        foreach (var parameter in constructor.Parameters)
        {
            if (HasAttribute(parameter.Type, GenerateAdapterAttributeName))
            {
                var ns = parameter.Type.ContainingNamespace.ToDisplayString();
                var stem = GetStem(parameter.Type.Name);
                arguments.Add(SourceTemplates.RenderAdapterArgument(ns, stem, parameter.Type.Name, argIndex++));
                argumentTypes.Add("typeof(global::SpaceBattle.Core.IGameItem)");
                dependencies.Add($"\"{parameter.Type.Name}.AdapterFactory\"");
            }
            else if (HasAttribute(parameter, CommandParameterAttributeName))
            {
                var type = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                arguments.Add(SourceTemplates.RenderParameterArgument(type, argIndex++));
                argumentTypes.Add($"typeof({type})");
            }
            else
            {
                var type = parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                arguments.Add(SourceTemplates.RenderDependencyArgument(type, parameter.Type.Name));
                dependencies.Add($"\"{parameter.Type.Name}\"");
            }
        }

        var compatibleRules = command.GetAttributes()
            .Where(static attribute => attribute.AttributeClass!.ToDisplayString() == CompatibleRuleAttributeName)
            .Select(static attribute => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(
                (string)attribute.ConstructorArguments[0].Value!, quote: true));

        return SourceTemplates.RenderResource("CommandRegistration.txt", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CommandName"] = command.Name,
            ["CommandType"] = commandType,
            ["Arguments"] = string.Join(", ", arguments),
            ["ArgumentTypes"] = string.Join(", ", argumentTypes),
            ["CompatibleRules"] = string.Join(", ", compatibleRules),
            ["Dependencies"] = string.Join(", ", dependencies)
        });
    }

    private static string GetStem(string interfaceName) =>
        Regex.Replace(interfaceName, "^I(?=[A-Z])", string.Empty);

    private static bool HasAttribute(ISymbol symbol, string attributeName) =>
        symbol.GetAttributes().Any(attribute => attribute.AttributeClass!.ToDisplayString() == attributeName);
}
