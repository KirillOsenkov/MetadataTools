using System;
using System.Collections.Generic;
using System.IO;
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
        private const string DesktopFramework = ".NETFramework,Version=v4.8";

        // Version mismatches are only reported for strong-named assemblies.
        // The metadata needs a public key for that, and any bytes are accepted.
        private static readonly byte[] PublicKey = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };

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
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        public void OtherHostsKeepStrictVersionChecks(bool modernHost, bool desktopHost, bool unknownHost)
        {
            var consumer = WriteConsumer("10.0.0.0");
            if (modernHost)
            {
                WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);
            }

            if (desktopHost)
            {
                WriteAssembly("DesktopApp", "1.0.0.0", DesktopFramework, consumer, entryPoint: true);
            }

            if (unknownHost)
            {
                WriteAssembly("UnknownApp", "1.0.0.0", null, consumer, entryPoint: true);
            }

            var diagnostics = Check();

            AssertVersionMismatch(Assert.Single(diagnostics));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ModernReferencerDoesNotNeedModernHost(bool desktopHost)
        {
            var consumer = WriteConsumer("10.0.0.0", consumerFramework: ModernFramework);
            if (desktopHost)
            {
                WriteAssembly("DesktopApp", "1.0.0.0", DesktopFramework, consumer, entryPoint: true);
            }

            var diagnostics = Check();

            Assert.Empty(diagnostics);
        }

        [Fact]
        public void ModernReferencerStillReportsDowngrade()
        {
            WriteConsumer("7.0.0.0", consumerFramework: ModernFramework);

            var diagnostics = Check();

            AssertVersionMismatch(Assert.Single(diagnostics));
        }

        [Theory]
        [InlineData(false, false, true)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public void DesktopReferencerUsesEntryPoints(bool modernHost, bool desktopHost, bool expectMismatch)
        {
            // .NET Core apps do contain net472 assemblies, so the referencer alone doesn't decide.
            var consumer = WriteConsumer("10.0.0.0", consumerFramework: DesktopFramework);
            if (modernHost)
            {
                WriteAssembly("ModernApp", "1.0.0.0", ModernFramework, consumer, entryPoint: true);
            }

            if (desktopHost)
            {
                WriteAssembly("DesktopApp", "1.0.0.0", DesktopFramework, consumer, entryPoint: true);
            }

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

            AssertVersionMismatch(Assert.Single(diagnostics, IsVersionMismatch));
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

        private AssemblyNameReference WriteConsumer(
            string dependencyVersion, bool includeRequiredMethod = true, string consumerFramework = StandardFramework)
        {
            var dependency = WriteAssembly("Dependency", dependencyVersion, StandardFramework,
                includeRequiredMethod: includeRequiredMethod);
            dependency.Version = new Version(8, 0, 0, 0);
            return WriteAssembly("Consumer", "2.3.4.5", consumerFramework, dependency);
        }

        private AssemblyNameReference WriteAssembly(
            string name, string version, string framework, AssemblyNameReference reference = null,
            bool entryPoint = false, bool includeRequiredMethod = true)
        {
            var identity = new AssemblyNameDefinition(name, Version.Parse(version));
            if (name == "Dependency")
            {
                identity.PublicKey = PublicKey;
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

        private IReadOnlyList<string> Check()
        {
            // The parser treats rooted Unix paths as Windows-style roots, so include the fixture relatively.
            var commandLine = CommandLine.Parse(new[] { "." }, directory);
            Assert.NotNull(commandLine);
            commandLine.EnableDefaultOutput = false;
            return new Checker(commandLine).CheckCore(commandLine.AppConfigFiles).ActualDiagnostics;
        }

        private static bool IsVersionMismatch(string line)
        {
            return line.StartsWith("Assembly `Consumer", StringComparison.Ordinal) &&
                line.Contains("is referencing `Dependency,");
        }

        private static void AssertVersionMismatch(string diagnostic)
        {
            Assert.True(IsVersionMismatch(diagnostic), diagnostic);
        }

        public void Dispose()
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
