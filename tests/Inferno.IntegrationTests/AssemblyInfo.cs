using Xunit;

// InfernoServerFactory passes its settings through process-wide environment
// variables, because Program.cs reads the data directory and voice settings
// before the host is built. Two factories running at once would overwrite each
// other's settings, so the integration tests run strictly sequentially.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
