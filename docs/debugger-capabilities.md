# Debugger capability measurements

This is an initial measurement, not a Visual Studio parity claim. The watch
probe builds a small VB `net10.0` console program with portable symbols, stops
at a source breakpoint and evaluates expressions through Basalt's debug service
and a real netcoredbg process. Basalt translates VB expressions into candidate
adapter expressions, so a passing result measures the combined path, not native
VB evaluation by netcoredbg. The probe checks exact values and bounds the build
and debug operations. A missing adapter skips the test; a skip is not evidence.

Run from the repository root, with .NET 10 and netcoredbg installed and
`BASALT_NETCOREDBG` set if the adapter is not in a location found by Basalt:

```sh
dotnet test tests/Basalt.Tests --filter 'FullyQualifiedName~DebuggerCapability'
```

## Observations

On 2026-11-08, macOS 27.0 arm64, .NET SDK 10.0.401 / runtime
10.0.12 and netcoredbg `3.2.0-1 (9744e1f, Release)`, the watch probe
passed at repository revision `acff6a2` with the new probe in the working
tree. The adapter was discovered at Basalt's local debugger location. The
existing handled-exception journey also passed in the same environment. A
second target kept a worker thread alive while stopped on the main thread; the
stable test checks enumeration and mutates a local through direct DAP requests.
The opt-in report prints raw adapter responses and additional VB results:

```sh
dotnet test tests/Basalt.Tests --no-build --no-restore --filter 'FullyQualifiedName~DebuggerCapability'
BASALT_DEBUGGER_CAPABILITY_REPORT=1 dotnet test tests/Basalt.Tests --no-build --no-restore --filter 'FullyQualifiedName~ReportsAdapterRequestsAndVisualBasicExpressions' --logger 'console;verbosity=detailed'
dotnet test tests/Basalt.Tests --no-build --no-restore --filter 'FullyQualifiedName~WithBreakWhenThrownOnAHandledExceptionStopsAtTheThrowAndSaysWhatWasThrown'
```

Build the test project first when using `--no-build`. The deterministic run
passed two tests; it skipped the opt-in report. The separately enabled report
and the exception journey each passed one test. A passing report means the
probe completed; its printed values and refusals are observations, not all
asserted capabilities.

| Area | Evidence and limits |
| --- | --- |
| VB watch expressions | The probe returned the expected values for a local, `Mod`, `<>`, array indexing, `Not`, `AndAlso`, string concatenation, `CStr` and string `Length`. |
| Additional VB expressions | `missing Is Nothing` returned `True`, the default property `holder(1)` returned `41`, and escaped identifier `[Class]` returned `9`. Runtime type operators are covered separately below. |
| Runtime type operators | Real adapter controls reject C# `is`, `as` and casts as unimplemented; reflection alternatives also failed. The earlier `DirectCast(boxed, String)` result was an operand read, not a checked cast. Basalt now refuses `DirectCast`, `TryCast`, `CType` and `TypeOf`, including nested forms, without sending an evaluate request. Real watch/Immediate tests cover both matching and mismatching `DirectCast` targets and preserve the original local. |
| Value editing and Immediate statements | Direct DAP probes measured integer mutation through `setVariable` and `setExpression`. Basalt Immediate now uses one `setVariable` request for a literal assignment to a uniquely writable local in the selected VB frame, followed by independent readback. Real adapter tests cover integer, string and Boolean locals, cancellation after dispatch, concurrent Continue, stale session and timeout. Exception stops, members, indexing, computed values and arbitrary statements remain unsupported. This is not evidence for every frame, type or runtime. |
| Numeric conversions | `DebuggerVisualBasicConversionTests` compares paused watch/Immediate results with values computed by the compiled VB program. Numeric conversions use numeric/Boolean literal operands or unambiguous primitive locals reported by the adapter. Boolean locals retain VB’s negative-one/all-bits-set convention; unsigned destinations and ordinary numeric locals have real-adapter cases. Members, calls, unrecognized type metadata and other unbound operands are refused. Type-dependent watch reads finish before Immediate or Continue proceeds. Real held-request tests cover queuing, stop and bounded discovery/evaluation timeouts; uncertainty after evaluation dispatch stops the captured session. The adapter refused changing a boxed Boolean to an Integer through the tested literal setter, so no successful runtime-type mutation is claimed. This is a bounded local conversion path, not a full typed VB evaluator. |
| Breakpoint conditions | `ParserBackedBreakpointConditionTests` checks `Not i < 4` and `(i And 1) = 0 AndAlso i > 2` against a real five-pass loop. Both stop at `i = 4`, `total = 6`, matching direct C# adapter controls. Direct expressions share the watch parser/writer; invocation binding and unsupported syntax retain the compatibility path. `MyClass` is excluded from the new direct subset because `this` would change nonvirtual dispatch semantics. Full typed VB conditions remain incomplete. |
| Breakpoint preparation and startup | Real delayed-preparation tests verify that an old condition cannot replace a newer one and that startup waits for the latest choices before `configurationDone`. Real delayed-event/adapter-exit/attach-refusal tests check initialization ordering, termination after adapter exit and preservation of a replacement session. These are the recorded local adapter/platform results, not a cross-platform guarantee. |
| Exceptions | Enabling break-on-thrown stopped at a handled `InvalidOperationException` and reported its type and message in the existing UI journey. Per-exception rules and other filter behavior remain unprobed. Basalt exposes broad thrown and user-unhandled settings. |
| Async stepping | On macOS ARM64, netcoredbg 3.2.0-1 stops the IDE at a breakpoint on `Await`, then F10 reaches the first line after resumption and F10 again reaches the return. Variables and Watch display the VB async locals after the steps. `F10StepsAcrossAwaitAndKeepsTheAsyncLocalsAndWatch` passed with both the shell and debuggee targeting .NET 10, and with both targeting .NET 11. |
| Threads and source loading | On macOS ARM64 with netcoredbg 3.2.0-1, Call Stack lists the stopped main thread and named worker. Selecting the worker shows its stack, VB source line and local value in Variables and Watch. Switching back restores the main thread's source and values. The IDE journey passed with native .NET 10 and .NET 11 targets. External source retrieval and external symbols are unverified. |
| Runtime, architecture and OS | Only combinations explicitly recorded above are measured. Windows, Linux, other macOS architectures and other runtimes/adapters are unverified. |
| Edit and Continue | Debugger Edit and Continue is unprobed; normal-run Hot Reload is a separate feature. |

The expression corpus does not establish VB language equivalence. Other
`Nothing` comparisons, casts and default properties, as well as LINQ, `Option
Compare`, late binding, asynchronous frames, iterators and closures need
separate real-program probes. Exception filters, mutation of other value kinds
and thread switching also need measurements across runtime, OS and architecture.

Guarded literal-local editing and direct-condition parsing are integrated with
the limits above. The condition and startup measurements were added on
2026-11-09 in the same recorded environment, from the working tree based on
`9f274b0`. VB semantic coverage remains partial; these results do not select an
evaluator strategy for the unsupported forms.
