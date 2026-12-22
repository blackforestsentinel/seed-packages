# Running the tests

```
dotnet test --solution Bfs.Seed.slnx
```

This runs `Bfs.Seed.Storage.Tests` and `Bfs.Seed.Storage.ImplementationTests` (with the other test projects of the
solution) on the in-memory fakes. Only the tests of the older Azure SDK layer (`AzuriteTests`, `SEED_REQUIRE_AZURITE`) need
Azurite by default; the store tests use it only when asked to: Filters go after `--`, for example
`-- --filter-class "*Backup*"`.

| Variable | Effect |
| --- | --- |
| `SENTINEL_STORAGE_AZURITE=true` | Also runs the tests against Azurite on its default ports. |
| `SENTINEL_STORAGE_AZURITE_CONNECTION=<connection string>` | With the variable above: the Azurite to use when it does not run on the default ports, for both test projects. |
| `SENTINEL_STORAGE_FTPS=127.0.0.1:<port>` | Also runs the FTPS tests against `Backups/ftps-test-server.py`. |
| `SENTINEL_STORAGE_LATE_TIMERS=<milliseconds>` | The test clock sets every timer that much real time late. See below. |

## How many tests run at once

A run starts one test process per test project. Each process runs as many test threads as the machine has processors.
The tests that need much processor time (3 to 18 seconds alone) and the heavier Azurite tests (2 to 7 seconds alone)
can run into their 60 second limit on a busy machine. The long pole is the ImplementationTests project (3 to 5 minutes).

To change it for one run:

- `--max-parallel-test-modules <n>` limits the test processes of a run.
- `-- --max-threads <n>` limits the test threads in each process.

## When Azurite tests run into their limit

All Azurite tests of a run share one Azurite, and it answers on one thread. The tests with the most calls feel it first:
the cases of `BackupRestoreResumeTests_Azurite` that let a restore die at every write make about 2,500 calls one after
the other (21 to 23 restores that die, each called again). Two things made them time out on 2026-12-21, and neither
is in the tests or the library:

- **What earlier runs left in Azurite.** While tables change, Azurite writes its whole table database to disk every
  5 seconds and answers nothing meanwhile. After a day of runs that database held 1,794 tables in 188 MB and each
  write took 0.85 seconds. Start Azurite with an empty `--location` when it has run for a while.
- **A notebook on battery.** The class alone then took 5 min 25 s and 3 min 50 s instead of 43 s, and
  its heaviest cases ran into the limit. Run the Azurite tests on mains power.

Measured on mains power on a machine with 22 processors:

| Azurite | The class alone | Slowest Azurite test of a solution run |
| --- | --- | --- |
| New, with an empty `--location` | 27 s | 31 s |
| New, with the table database of that day | 35 s | 43 s |
| The one that had run all day | 43 s | over 60 s for one case in the run of that afternoon |

To compare with a second Azurite, start it on other ports and name it in `SENTINEL_STORAGE_AZURITE_CONNECTION`.

## Tests that move the clock

Such a test starts with `Env.TrackFlow();` (`env.TrackFlow();` in the ImplementationTests) and moves the clock with
`AdvanceAsync`, `AdvanceUntilAsync`, or `Advance` followed by `SettleAsync`. Don't wait with `Task.Delay` for the library.

- `SettleAsync` waits until the library is idle. It counts the backend calls of the fakes, the continuations that
  wait for a thread, and the threads that run code the test started, wherever that code runs.
- `AdvanceUntilAsync` also waits until a timer is set on the clock before each step. A task that is not complete
  while nothing waits for the clock cannot be completed by moving the clock on.
- Not counted is work of the library that waits in the queue of the thread pool without a call in between, for example
  the body of a parallel loop that has not started. For this `SettleAsync` of `Bfs.Seed.Storage.Tests` still pauses
  for 2 ms (10 ms on Azurite) once nothing is under way.

Run the tests with `SENTINEL_STORAGE_LATE_TIMERS=120` after you change tests or library code that waits on the clock.
A test that moves the clock before the library is idle then fails every time instead of once in many runs.
`ClockTests` in `Bfs.Seed.Storage.Tests` holds the tests of these helpers.
