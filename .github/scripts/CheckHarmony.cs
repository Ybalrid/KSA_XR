#:property TargetFramework=net10.0
#:property PlatformTarget=x64
#:property PublishAot=false

using System.Reflection;
using System.Runtime.Loader;

if (args is not [var modOutput, var gameAssemblies])
{
	Console.Error.WriteLine("Usage: CheckHarmony <mod output directory> <KSA assembly directory>");
	return 2;
}

var summary = new List<string> { "### Harmony patch compatibility", "" };
var failedPatches = new List<string>();
try
{
	var modDirectory = Path.GetFullPath(modOutput);
	var gameDirectory = Path.GetFullPath(gameAssemblies);
	var context = AssemblyLoadContext.Default;
	context.Resolving += (loadContext, name) =>
	{
		foreach (var directory in new[] { modDirectory, gameDirectory })
		{
			var path = Path.Combine(directory, name.Name + ".dll");
			if (File.Exists(path))
				return loadContext.LoadFromAssemblyPath(path);
		}
		return null;
	};

	var game = context.LoadFromAssemblyPath(Path.Combine(gameDirectory, "KSA.dll"));
	summary.Add($"KSA {game.GetName().Version}");
	summary.Add("");
	var mod = context.LoadFromAssemblyPath(Path.Combine(modDirectory, "KSA_XR.dll"));
	var entryPoint = mod.GetType("KSA.XR.ModInit", throwOnError: true)!;
	var install = entryPoint.GetMethod("InstallPatches", BindingFlags.Static | BindingFlags.NonPublic)
		?? throw new MissingMethodException(entryPoint.FullName, "InstallPatches");

	var optionalPatches = ((string Name, bool Installed)[])install.Invoke(null, null)!;
	Report("Core patches installed");
	foreach (var (name, installed) in optionalPatches)
	{
		Report(installed ? $"{name} patches installed" : $"{name} patches failed to install");
		if (!installed) failedPatches.Add(name);
	}
	return 0;
}
catch (Exception error)
{
	Report("Required patch check failed. See the run log for details.");
	Console.Error.WriteLine(error is TargetInvocationException { InnerException: { } inner } ? inner : error);
	return 1;
}
finally
{
	if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } path)
		File.AppendAllLines(path, summary);

	if (failedPatches.Count > 0 && Environment.GetEnvironmentVariable("GITHUB_OUTPUT") is { Length: > 0 } output)
		File.AppendAllLines(output, [$"failed_patches={string.Join(", ", failedPatches)}"]);
}

void Report(string message)
{
	Console.WriteLine(message);
	summary.Add($"- {message}");
}
