using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("LlamaApp.LlamaCpp.Tests")]
[assembly: InternalsVisibleTo("LlamaApp.Tests")]
// The app's delete flow matches download identities (SameDownloadModel)
// against the server's list — expose internals to the app assembly too.
[assembly: InternalsVisibleTo("LlamaApp")]
