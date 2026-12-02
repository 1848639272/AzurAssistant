using System.Runtime.CompilerServices;

// The offline replay tool (tools/OfflineReplay, never shipped) runs the assistant's own recognizers on saved screenshots.
[assembly: InternalsVisibleTo("OfflineReplay")]
