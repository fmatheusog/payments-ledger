using Xunit.Sdk;
using Xunit.v3;

// The concurrency cases share one PostgreSQL connection budget and must run one at a time.
[assembly: Parallelization(Mode = ParallelMode.None)]
