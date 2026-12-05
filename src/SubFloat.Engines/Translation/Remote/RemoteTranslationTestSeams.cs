using System.Runtime.CompilerServices;

// Test-only visibility: lets the engine tests inspect the translator's owned transport configuration
// (OpenAiCompatibleTranslator.CreateHttpHandler). Production assemblies cannot see these internals.
[assembly: InternalsVisibleTo("SubFloat.Engines.Tests")]
