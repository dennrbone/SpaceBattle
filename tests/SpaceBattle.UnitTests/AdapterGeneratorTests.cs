using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using SpaceBattle.AdapterGenerator;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class AdapterGeneratorTests
{
    [Fact]
    public void GeneratesAdapterFactoryAndCommandRegistrationForSecondInterface()
    {
        const string source = """
            using SpaceBattle.Core;

            namespace SpaceBattle.GeneratorSample;

            [GenerateAdapter]
            public interface IBeaconTarget
            {
                int Frequency { get; set; }

                int Channel { get; }

                [Computed]
                int SignalStrength { get; }
            }

            [GenerateCommand]
            internal sealed class TuneBeacon(IBeaconTarget target) : ICommand
            {
                public void Execute() => target.Frequency += target.Channel + target.SignalStrength;
            }
            """;

        var (driverResult, outputCompilation) = RunGenerator(source);

        Assert.Empty(driverResult.Diagnostics);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var files = Assert.Single(driverResult.Results).GeneratedSources
            .ToDictionary(file => file.HintName, file => file.SourceText.ToString(), StringComparer.Ordinal);
        Assert.Equal(
            ["BeaconTargetAdapter.g.cs", "BeaconTargetAdapterFactory.g.cs", "GeneratedRegistrations.g.cs", "IBeaconTargetAdapterFactory.g.cs"],
            files.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("class BeaconTargetAdapter(", files["BeaconTargetAdapter.g.cs"], StringComparison.Ordinal);
        Assert.Contains("interface IBeaconTargetAdapterFactory", files["IBeaconTargetAdapterFactory.g.cs"], StringComparison.Ordinal);
        Assert.Contains("class BeaconTargetAdapterFactory(", files["BeaconTargetAdapterFactory.g.cs"], StringComparison.Ordinal);
        Assert.Contains("\"Commands.TuneBeacon\"", files["GeneratedRegistrations.g.cs"], StringComparison.Ordinal);
        Assert.Contains("Resolve<global::SpaceBattle.Core.ICommand>(\"Ioc.Register\"", files["GeneratedRegistrations.g.cs"], StringComparison.Ordinal);

        WithLoadedAssembly(outputCompilation, assembly =>
        {
            var scope = new BattleScope(new Battlefield(5, 5), null);
            var registrations = assembly.GetType("SpaceBattle.UnitTests.GeneratedRegistrations", throwOnError: true)!;
            registrations.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scope]);

            scope.Resolve<ICommand>("Ioc.Register", "IBeaconTarget.SignalStrength",
                (BattleScope.Factory)((_, args) => (int)((IGameItem)args[0]).GetValue("Bonus") * 2)).Execute();

            var item = new GameItem();
            item.SetValue("Frequency", 10);
            item.SetValue("Channel", 3);
            item.SetValue("Bonus", 4);

            var factoryType = assembly.GetType("SpaceBattle.GeneratorSample.IBeaconTargetAdapterFactory", throwOnError: true)!;
            var factory = typeof(BattleScope).GetMethod(nameof(BattleScope.Resolve))!
                .MakeGenericMethod(factoryType)
                .Invoke(scope, ["IBeaconTarget.AdapterFactory", Array.Empty<object>()])!;
            var adapter = factoryType.GetMethod("Create")!.Invoke(factory, [item])!;

            var targetType = assembly.GetType("SpaceBattle.GeneratorSample.IBeaconTarget", throwOnError: true)!;
            Assert.Equal(10, targetType.GetProperty("Frequency")!.GetValue(adapter));
            Assert.Equal(3, targetType.GetProperty("Channel")!.GetValue(adapter));
            Assert.Equal(8, targetType.GetProperty("SignalStrength")!.GetValue(adapter));

            targetType.GetProperty("Frequency")!.SetValue(adapter, 15);
            Assert.Equal(15, item.GetValue("Frequency"));

            var command = scope.Resolve<ICommand>("Commands.TuneBeacon", item);
            command.Execute();
            Assert.Equal(26, item.GetValue("Frequency"));
        });
    }

    [Fact]
    public void GeneratesAgainstExistingFactoryInterfaceAndResolvesExtraCommandDependencies()
    {
        const string source = """
            using SpaceBattle.Core;

            namespace SpaceBattle.GeneratorSample;

            public sealed record ProbeOffset(int Delta);

            [GenerateAdapter]
            public interface IProbeTarget
            {
                int Power { get; set; }
            }

            public interface IProbeTargetAdapterFactory
            {
                IProbeTarget Create(IGameItem item);
            }

            [GenerateAdapter]
            public interface PlainTarget
            {
                int Level { get; }
            }

            [GenerateCommand]
            internal sealed class AdjustProbe(IProbeTarget target, ProbeOffset offset) : ICommand
            {
                public void Execute() => target.Power += offset.Delta;
            }
            """;

        var (driverResult, outputCompilation) = RunGenerator(source);

        Assert.Empty(driverResult.Diagnostics);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var files = Assert.Single(driverResult.Results).GeneratedSources
            .ToDictionary(file => file.HintName, file => file.SourceText.ToString(), StringComparer.Ordinal);
        Assert.Equal(
            ["GeneratedRegistrations.g.cs", "IPlainTargetAdapterFactory.g.cs", "PlainTargetAdapter.g.cs",
                "PlainTargetAdapterFactory.g.cs", "ProbeTargetAdapter.g.cs", "ProbeTargetAdapterFactory.g.cs"],
            files.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(files.Values, text => text.Contains("interface IProbeTargetAdapterFactory", StringComparison.Ordinal));

        WithLoadedAssembly(outputCompilation, assembly =>
        {
            var scope = new BattleScope(new Battlefield(5, 5), null);
            var registrations = assembly.GetType("SpaceBattle.UnitTests.GeneratedRegistrations", throwOnError: true)!;
            registrations.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scope]);

            var offsetType = assembly.GetType("SpaceBattle.GeneratorSample.ProbeOffset", throwOnError: true)!;
            var offset = Activator.CreateInstance(offsetType, 7)!;
            scope.Resolve<ICommand>("Ioc.Register", "ProbeOffset", (BattleScope.Factory)((_, _) => offset)).Execute();

            var item = new GameItem();
            item.SetValue("Power", 5);
            item.SetValue("Level", 9);

            scope.Resolve<ICommand>("Commands.AdjustProbe", item).Execute();
            Assert.Equal(12, item.GetValue("Power"));
            Assert.Equal(9, scope.Resolve<int>("PlainTarget.Level", item));
        });
    }

    [Fact]
    public void GeneratesMultiAdapterCommandsAndAssemblyDependencyRegistrations()
    {
        var coreDependency = Assert.Single(typeof(Battle).Assembly.GetCustomAttributes<DependencyAttribute>());
        Assert.Equal((typeof(IMovingObject), nameof(IMovingObject.Velocity), typeof(VelocityStrategy)),
            (coreDependency.Contract, coreDependency.PropertyName, coreDependency.Strategy));

        const string source = """
            using SpaceBattle.Core;
            using SpaceBattle.GeneratorSample;

            [assembly: Dependency(typeof(ITransferTarget), nameof(ITransferTarget.Tripled), typeof(TripledChargeStrategy))]
            [assembly: Dependency(typeof(ITransferTarget), nameof(ITransferTarget.Doubled), typeof(DoubledChargeStrategy))]

            namespace SpaceBattle.GeneratorSample;

            [GenerateAdapter]
            public interface ITransferTarget
            {
                int Charge { get; set; }

                [Computed]
                int Doubled { get; }

                [Computed]
                int Tripled { get; }
            }

            internal sealed class DoubledChargeStrategy : IPropertyStrategy
            {
                public object Resolve(IGameItem item) => (int)item.GetValue("Charge") * 2;
            }

            internal sealed class TripledChargeStrategy : IPropertyStrategy
            {
                public object Resolve(IGameItem item) => (int)item.GetValue("Charge") * 3;
            }

            [GenerateCommand]
            internal sealed class TransferCharge(ITransferTarget receiver, ITransferTarget donor) : ICommand
            {
                public void Execute()
                {
                    receiver.Charge += donor.Doubled + donor.Tripled;
                    donor.Charge = 0;
                }
            }
            """;

        var (driverResult, outputCompilation) = RunGenerator(source);

        Assert.Empty(driverResult.Diagnostics);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        WithLoadedAssembly(outputCompilation, assembly =>
        {
            var scope = new BattleScope(new Battlefield(5, 5), null);
            var registrations = assembly.GetType("SpaceBattle.UnitTests.GeneratedRegistrations", throwOnError: true)!;
            registrations.GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scope]);

            var receiver = new GameItem();
            receiver.SetValue("Charge", 3);
            var donor = new GameItem();
            donor.SetValue("Charge", 4);

            scope.Resolve<ICommand>("Commands.TransferCharge", receiver, donor).Execute();

            Assert.Equal(23, receiver.GetValue("Charge"));
            Assert.Equal(0, donor.GetValue("Charge"));
        });
    }

    [Fact]
    public void CompilesTypedRegistrationsInAnExternalAssemblyWithoutFriendAccess()
    {
        var (_, compilation) = RunGenerator("""
            using SpaceBattle.Core;
            namespace Demo;
            [GenerateAdapter]
            internal interface IScore { int Score { get; set; } }
            [GenerateCommand, CompatibleRule("Movement"), CompatibleRule("RotateClockwise")]
            internal sealed class Bonus(IFuelTank tank, [CommandParameter] int amount) : ICommand
            {
                public void Execute() => tank.Fuel += amount;
            }
            public static class Module
            {
                public static BattleScopeParent Create() => new("demo/1", Demo.GeneratedRegistrations.Register);
            }
            """, "Demo");
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Fact]
    public void RegistersANewGeneratedMovementOperationAndItsDependencyBeforeLoadingJson()
    {
        const string source = """
            using SpaceBattle.Core;

            namespace SpaceBattle.GeneratorSample;

            [GenerateCommand]
            [CompatibleRule("Movement")]
            internal sealed class RestoreFuel(IFuelTank target, ExtraFuel extra) : ICommand
            {
                public void Execute() => target.Fuel += extra.Amount;
            }

            internal sealed record ExtraFuel(int Amount);
            """;

        var (driverResult, outputCompilation) = RunGenerator(source);
        Assert.Empty(driverResult.Diagnostics);

        WithLoadedAssembly(outputCompilation, assembly =>
        {
            var commandType = assembly.GetType("SpaceBattle.GeneratorSample.RestoreFuel", throwOnError: true)!;
            Assert.Equal("Movement", commandType.GetCustomAttribute<CompatibleRuleAttribute>()!.RuleName);
            var register = assembly.GetType("SpaceBattle.UnitTests.GeneratedRegistrations", throwOnError: true)!
                .GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!;
            var extraType = assembly.GetType("SpaceBattle.GeneratorSample.ExtraFuel", throwOnError: true)!;
            var extra = Activator.CreateInstance(extraType, 2)!;
            var config = new BattleConfig
            {
                Width = 5,
                Height = 5,
                MovementFuelCost = 2,
                MovementJson = """["Commands.RestoreFuel", "Commands.CheckFuel", "Commands.Move"]"""
            };

            var missingDependency = Assert.Throws<FormatException>(() => new Battle(config, scope => register.Invoke(null, [scope])));
            Assert.Contains("requires dependency 'ExtraFuel'", missingDependency.Message);
            Assert.Throws<FormatException>(() => new Battle(config));

            var battle = new Battle(config, scope =>
            {
                register.Invoke(null, [scope]);
                scope.Register("ExtraFuel", (_, _) => extra);
            });
            var ship = battle.AddShip(10, 1, new(3, 1), new(1, 0), 0);
            var move = new MovementOrder(1, 10);
            battle.Submit(move);
            battle.Submit(move);

            Assert.Equal((move, OrderResult.Executed), battle.ProcessNextOrder());
            Assert.Equal((new Vector2D(4, 1), 2), (ship.Position, ship.Fuel));
            Assert.Equal((move, OrderResult.OutsideBattlefield), battle.ProcessNextOrder());
            Assert.Equal((new Vector2D(4, 1), 2), (ship.Position, ship.Fuel));
        });
    }

    [Fact]
    public void GeneratesPerCommandParameterArgumentsWithoutSharedScopeDependency()
    {
        const string source = """
            using SpaceBattle.Core;

            namespace SpaceBattle.GeneratorSample;

            [GenerateCommand]
            internal sealed class AddFuel(IFuelTank target, [CommandParameter] FuelTransferRequest request) : ICommand
            {
                public void Execute() => target.Fuel += request.Amount;
            }
            """;

        var (driverResult, outputCompilation) = RunGenerator(source);
        Assert.Empty(driverResult.Diagnostics);

        WithLoadedAssembly(outputCompilation, assembly =>
        {
            var register = assembly.GetType("SpaceBattle.UnitTests.GeneratedRegistrations", throwOnError: true)!
                .GetMethod("Register", BindingFlags.Static | BindingFlags.NonPublic)!;
            var scope = new BattleScope(new Battlefield(5, 5), null);
            register.Invoke(null, [scope]);

            var item = new GameItem();
            item.SetValue("Fuel", 1);
            var first = scope.Resolve<ICommand>("Commands.AddFuel", item, new FuelTransferRequest(2));
            var second = scope.Resolve<ICommand>("Commands.AddFuel", item, new FuelTransferRequest(5));

            first.Execute();
            Assert.Equal(3, item.GetValue("Fuel"));
            second.Execute();
            Assert.Equal(8, item.GetValue("Fuel"));
        });
    }

    [Fact]
    public void SkipsGenerationWhenCompilationHasNoMarkedDeclarations()
    {
        const string source = """
            namespace SpaceBattle.GeneratorSample;

            public sealed class UnrelatedType;
            """;

        var (driverResult, outputCompilation) = RunGenerator(source);

        Assert.Empty(driverResult.Diagnostics);
        Assert.Empty(driverResult.GeneratedTrees);
        Assert.DoesNotContain(outputCompilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void MissingTemplateResourceReportsItsName()
    {
        var error = Assert.Throws<InvalidOperationException>(() => SourceTemplates.Load("MissingTemplate.txt"));

        Assert.Contains("MissingTemplate.txt", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingTemplateValueReportsItsPlaceholder()
    {
        var values = new Dictionary<string, string> { ["Known"] = "value" };

        var error = Assert.Throws<InvalidOperationException>(() => SourceTemplates.Render("{{Known}} {{Missing}}", values));

        Assert.Contains("Missing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SubstitutesOnlyPlaceholdersInOriginalTemplate()
    {
        var values = new Dictionary<string, string> { ["Name"] = "{{Unknown}}", ["Other"] = "text" };

        var result = SourceTemplates.Render("{{Name}} { {{Other}} } {{Name}}", values);

        Assert.Equal("{{Unknown}} { text } {{Unknown}}", result);
    }

    private static (GeneratorDriverRunResult Result, Compilation OutputCompilation) RunGenerator(string source, string assembly = "SpaceBattle.UnitTests")
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Select(assembly => MetadataReference.CreateFromFile(assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(BattleScope).Assembly.Location))
            .DistinctBy(reference => reference.Display)
            .ToArray();

        var compilation = CSharpCompilation.Create(
            assemblyName: assembly,
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new AdapterSourceGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);
        return (driver.GetRunResult(), outputCompilation);
    }

    private static void WithLoadedAssembly(Compilation compilation, Action<Assembly> verify)
    {
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;

        var context = new CollectibleLoadContext();
        try
        {
            var assembly = context.LoadFromStream(stream);
            verify(assembly);
        }
        finally
        {
            context.Unload();
        }
    }

    private sealed class CollectibleLoadContext() : AssemblyLoadContext(isCollectible: true);
}
