using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using StarshipDaemon.Client;
using Xunit;

namespace StarshipDaemon.Client.Tests
{
    public sealed class AssemblyVersionTests
    {
        [Fact]
        public void ClientAssemblyVersion_MatchesCargoPackageVersion()
        {
            string cargoPath = FindCargoToml();
            string cargo = File.ReadAllText(cargoPath);
            Match match = Regex.Match(cargo, "^version\\s*=\\s*\"([^\"]+)\"", RegexOptions.Multiline);
            Assert.True(match.Success, "Cargo.toml package version was not found.");

            string numeric = match.Groups[1].Value.Split('-', 2)[0];
            Version cargoVersion = Version.Parse(numeric);
            Version expected = new Version(
                cargoVersion.Major,
                cargoVersion.Minor,
                Math.Max(cargoVersion.Build, 0),
                0);

            Version? actual = typeof(PromptClient).Assembly.GetName().Version;
            Assert.Equal(expected, actual);
        }

        private static string FindCargoToml([CallerFilePath] string sourceFile = "")
        {
            DirectoryInfo? directory = new DirectoryInfo(Path.GetDirectoryName(sourceFile)!);
            while (directory != null)
            {
                string candidate = Path.Combine(directory.FullName, "Cargo.toml");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("Cargo.toml was not found above the test source file.");
        }
    }
}
