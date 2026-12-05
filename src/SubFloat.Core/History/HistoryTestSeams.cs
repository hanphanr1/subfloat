using System.Runtime.CompilerServices;

// History fault-injection seams (file delete and writer stream hooks) are internal; only the Core test assembly sees them.
[assembly: InternalsVisibleTo("SubFloat.Core.Tests")]
