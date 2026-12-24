using Xunit;

// SecurityPipelineMetrics publishes on one process-wide Meter, and a MeterListener hears every
// measurement on it, whoever emitted it. Several test classes here attach a listener or emit on that
// meter, so run in parallel they count each other's measurements (tamp-build/tamp#298).
// The assembly is small; running its tests one at a time costs a few seconds.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
