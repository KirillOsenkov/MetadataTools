using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace BinaryCompatChecker.Tests
{
    public class AssemblyVersionTests : IDisposable
    {
        private const string ModernFramework = ".NETCoreApp,Version=v8.0";
        private const string StandardFramework = ".NETStandard,Version=v2.0";
        private readonly string directory = Directory.CreateTempSubdirectory("checkbinarycompat-tests-").FullName;

        [Theory]
        [InlineData("8.0.0.0", false)]
        [InlineData("10.0.0.0", false)]
        [InlineData("7.0.0.0", true)]
        public void ModernHostUsesVersionFloor(string actualVersion, bool expectMismatch)
        {
            var consumer = WriteConsumer(actualVersion);
            WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);

            var diagnostics = Check();

            if (expectMismatch)
            {
                AssertVersionMismatch(Assert.Single(diagnostics));
            }
            else
            {
                Assert.Empty(diagnostics);
            }
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, true, false, false)]
        [InlineData(true, true, false, false)]
        [InlineData(true, false, true, false)]
        [InlineData(true, false, false, true)]
        public void OtherHostsAndAppConfigsKeepStrictVersionChecks(
            bool modernHost, bool desktopHost, bool unknownHost, bool appConfig)
        {
            var consumer = WriteConsumer("10.0.0.0");
            if (modernHost)
            {
                WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);
            }

            if (desktopHost)
            {
                WriteAssembly("DesktopApp", "1.0.0.0", ".NETFramework,Version=v4.8", consumer, entryPoint: true);
            }

            if (unknownHost)
            {
                WriteAssembly("UnknownApp", "1.0.0.0", null, consumer, entryPoint: true);
            }

            if (appConfig)
            {
                File.WriteAllText(Path.Combine(directory, "Manual.exe.config"), "<configuration/>");
            }

            var diagnostics = Check();

            AssertVersionMismatch(Assert.Single(diagnostics));
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void IncompleteNonModernClosureKeepsStrictVersionChecks(bool unknownHost, bool missingBridge)
        {
            var consumer = WriteConsumer("10.0.0.0");
            var bridge = WriteAssembly("Bridge", "1.0.0.0", StandardFramework, consumer);
            WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);
            WriteAssembly("OtherApp", "1.0.0.0", unknownHost ? null : ".NETFramework,Version=v4.8",
                bridge, entryPoint: true);
            if (missingBridge)
            {
                File.Delete(Path.Combine(directory, "Bridge.dll"));
            }

            var diagnostics = Check("!Bridge.dll");

            AssertVersionMismatch(Assert.Single(diagnostics.Where(IsVersionMismatch)));
        }

        [Fact]
        public void UnrelatedDesktopHostDoesNotPreventModernUpwardBinding()
        {
            var consumer = WriteConsumer("10.0.0.0");
            WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);
            WriteAssembly("DesktopApp", "1.0.0.0", ".NETFramework,Version=v4.8", entryPoint: true);

            Assert.Empty(Check());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ModernClosureScanReportsOnlyUnreferencedAssembly(bool closureOnly)
        {
            var consumer = WriteConsumer("10.0.0.0");
            WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);
            WriteAssembly("Unused", "1.0.0.0", StandardFramework);
            var closureArgument = "-closure:ModernApp.dll";
            var arguments = closureOnly ? new[] { closureArgument } : new[] { directory, closureArgument };
            var commandLine = CommandLine.Parse(arguments, directory);
            Assert.NotNull(commandLine);
            Assert.Equal(closureOnly, commandLine.ClosureOnlyMode);
            commandLine.EnableDefaultOutput = false;

            var diagnostics = new Checker(commandLine).CheckCore(commandLine.AppConfigFiles).ActualDiagnostics;

            Assert.Equal("Unreferenced assembly: Unused.dll", Assert.Single(diagnostics));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IgnoreSourceVersionsHandlesDuplicateCallers(bool versionlessBaseline)
        {
            var dependency = WriteAssembly("Dependency", "10.0.0.0", StandardFramework);
            dependency.Version = new Version(8, 0, 0, 0);
            WriteAssembly("Consumer", "1.0.0.0", StandardFramework, dependency);
            File.Move(Path.Combine(directory, "Consumer.dll"), Path.Combine(directory, "ConsumerCopy.dll"));
            WriteAssembly("Consumer", "1.0.0.0", StandardFramework, dependency);
            var report = Path.Combine(directory, "baseline.txt");
            var commandLine = ParseCommandLine("-out:" + report, "-ignoreSourceVersions");
            Assert.False(new Checker(commandLine).Check().Success);
            var baseline = Assert.Single(File.ReadAllLines(report));
            if (versionlessBaseline)
            {
                File.WriteAllLines(report, new[] { baseline.Replace("Consumer, Version=1.0.0.0", "Consumer") });
            }

            var baselineBytes = File.ReadAllBytes(report);
            WriteAssembly("Consumer", "2.0.0.0", StandardFramework, dependency);

            Assert.True(new Checker(commandLine).Check().Success);
            Assert.Equal(baselineBytes, File.ReadAllBytes(report));

            WriteAssembly("Dependency", "11.0.0.0", StandardFramework);
            Assert.False(new Checker(commandLine).Check().Success);
        }

        [Theory]
        [InlineData("0102030405060708", null)]
        [InlineData(null, "fr")]
        public void HigherVersionMustHaveTheSameIdentity(string publicKeyToken, string culture)
        {
            var dependency = WriteAssembly("Dependency", "10.0.0.0", StandardFramework);
            dependency.Version = new Version(8, 0, 0, 0);
            if (publicKeyToken != null)
            {
                dependency.PublicKeyToken = Convert.FromHexString(publicKeyToken);
            }

            dependency.Culture = culture;
            var consumer = WriteAssembly("Consumer", "2.3.4.5", StandardFramework, dependency);
            WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);

            var diagnostics = Check();

            AssertVersionMismatch(Assert.Single(diagnostics.Where(IsVersionMismatch)));
        }

        [Fact]
        public void HigherVersionStillReportsMissingMembers()
        {
            var consumer = WriteConsumer("10.0.0.0", includeRequiredMethod: false);
            WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);

            var diagnostics = Check();

            Assert.DoesNotContain(diagnostics, IsVersionMismatch);
            Assert.Contains(diagnostics, line =>
                line.Contains("Failed to resolve member reference 'System.Void Api::Required()'"));
        }

        private AssemblyNameReference WriteConsumer(string dependencyVersion, bool includeRequiredMethod = true)
        {
            var dependency = WriteAssembly("Dependency", dependencyVersion, StandardFramework,
                includeRequiredMethod: includeRequiredMethod);
            dependency.Version = new Version(8, 0, 0, 0);
            return WriteAssembly("Consumer", "2.3.4.5", StandardFramework, dependency);
        }

        private AssemblyNameReference WriteAssembly(
            string name, string version, string framework, AssemblyNameReference reference = null,
            bool entryPoint = false, bool includeRequiredMethod = true)
        {
            var identity = new AssemblyNameDefinition(name, Version.Parse(version));
            if (name == "Dependency")
            {
                // Only the public key is needed for these metadata-only fixtures.
                identity.PublicKey = typeof(AssemblyDefinition).Assembly.GetName().GetPublicKey();
            }

            using var assembly = AssemblyDefinition.CreateAssembly(
                identity, name, entryPoint ? ModuleKind.Console : ModuleKind.Dll);
            var module = assembly.MainModule;
            if (framework != null)
            {
                var constructor = typeof(TargetFrameworkAttribute).GetConstructor(new[] { typeof(string) });
                var attribute = new CustomAttribute(module.ImportReference(constructor));
                attribute.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, framework));
                assembly.CustomAttributes.Add(attribute);
            }

            if (reference != null)
            {
                module.AssemblyReferences.Add(reference);
            }

            var type = new TypeDefinition("", "Api", TypeAttributes.Public, module.TypeSystem.Object);
            module.Types.Add(type);
            if (entryPoint || name == "Consumer" || includeRequiredMethod)
            {
                var method = new MethodDefinition(entryPoint ? "Main" : "Required",
                    MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
                var il = method.Body.GetILProcessor();
                if (name == "Consumer")
                {
                    var dependencyType = new TypeReference("", "Api", module, reference);
                    il.Emit(OpCodes.Call, new MethodReference("Required", module.TypeSystem.Void, dependencyType));
                }

                il.Emit(OpCodes.Ret);
                type.Methods.Add(method);
                if (entryPoint)
                {
                    module.EntryPoint = method;
                }
            }

            assembly.Write(Path.Combine(directory, name + ".dll"));
            return AssemblyNameReference.Parse(identity.FullName);
        }

        private IReadOnlyList<string> Check(params string[] options)
        {
            var commandLine = ParseCommandLine(options);
            return new Checker(commandLine).CheckCore(commandLine.AppConfigFiles).ActualDiagnostics;
        }

        private CommandLine ParseCommandLine(params string[] options)
        {
            var commandLine = CommandLine.Parse(new[] { directory }.Concat(options).ToArray(), directory);
            Assert.NotNull(commandLine);
            commandLine.EnableDefaultOutput = false;
            return commandLine;
        }

        private static bool IsVersionMismatch(string line)
        {
            return line.StartsWith("Assembly `Consumer", StringComparison.Ordinal) &&
                line.Contains("is referencing `Dependency,");
        }

        private static void AssertVersionMismatch(string diagnostic)
        {
            Assert.True(IsVersionMismatch(diagnostic), diagnostic);
            Assert.Contains("Consumer, Version=2.3.4.5", diagnostic);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
