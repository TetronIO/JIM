---
title: Troubleshooting Worker Restarts and Memory
description: What it means when a run ends because the Worker restarted or ran short of memory, how to fix it, and how to check.
type: troubleshooting
audience: operator
---

# Troubleshooting Worker Restarts and Memory

The Worker runs every Run Profile, so a run ends early when the Worker itself stops, or when it runs short of memory. Open the run's Activity from **Activity** in the portal, or with `Get-JIMActivity`; its message is the title of one of the entries below. The Worker's card on the [Operations](../configuration/operations.md) page shows how much memory it holds and how full the memory it draws on is, and reports **Memory low** from 85% in use. For errors recorded against individual objects, see [Troubleshooting Synchronisation](troubleshooting-synchronisation.md).

```jim-diagram
archetype: decision
title: A run the Worker ended early, by its message
desc: "For a run that ended early, read the message on the run's Activity. If it mentions memory (the Worker most likely ran out of memory, stopped the run because its memory was nearly exhausted, or the run ran out of memory and stopped), give JIM more memory or run less at once, with a smaller page size or fewer Run Profiles in parallel, then start the Run Profile again. If instead it says the task was abandoned due to a worker crash or restart, find out why the Worker stopped from its log, then start the Run Profile again. If it says neither, the Worker did not stop the run: see Troubleshooting Synchronisation. Either way, the new run's Activity should end Complete."
start: {label: A run ended early}
questions:
- {id: memory, label: 'Does the message mention memory?'}
- {id: abandoned, label: '`Task was abandoned`?', sub: crash or restart}
outcomes:
- {id: more, label: 'More memory, or run less', sub: 'then start the Run Profile again'}
- {id: log, label: Find why it stopped, sub: 'in the Worker''s log; then run again'}
- {id: objects, label: Not a Worker stop, sub: see Troubleshooting Synchronisation}
answers:
- {from: memory, to: more, label: 'yes'}
- {from: memory, to: abandoned, label: 'no'}
- {from: abandoned, to: log, label: 'yes'}
- {from: abandoned, to: objects, label: 'no'}
```

## :material-alert-octagon-outline: `Task was abandoned due to worker crash or restart.`

**What it means.** The worker stopped while it was running this Activity: it restarted, crashed, or its server went down. JIM marks the Activity **Failed with error** when the worker starts again, or when the worker has not reported progress for the [Stale task timeout](configuration.md#service-settings) Service Setting (five minutes by default). Whatever the run had already saved stays saved, and the next run carries on from the state JIM's data is in. An import stopped this way has saved only part of what it read, so JIM refuses to synchronise its Connected System until a Full Import of it completes ([why, and what to run](troubleshooting-synchronisation.md#failed-with-error-run-profile-cannot-run-an-import-of-connected-system-stopped-part-way-through-saving-what-it-read)).

When the Worker crashed, the message adds `The Worker crashed in`, naming where: a system library and function, such as `libgssapi_krb5.so.2 (gss_unwrap_iov)`, or a part of JIM. It also names the crash report, a file in the log volume such as `/var/log/jim/jim-worker-crash-1797745412-1.crashreport.reported.json`. A crash ends the process at once, before it can log anything, so the Worker's image is set up to write a report of where each thread was, and the Worker reads it when it starts again and logs it too. The report holds no memory contents, so no password or other secret is in it. The log volume keeps the ten most recent reports.

Otherwise, when the Worker's last heartbeat showed memory low, the message adds `The Worker most likely ran out of memory`, with the figures it last reported: the operating system stops a process that runs out of memory without a word, so that last reading is the evidence.

**How to fix.** Find out why the worker stopped, from its log (`docker logs jim.worker`, or **Logs** in the portal), then start the Run Profile again. If it crashed, keep the crash report it names and send it to Tetron support with the Worker's log, above all if it happens again. If it most likely ran out of memory, give JIM more memory, or run less at once, first; the Worker's card on the [Operations](../configuration/operations.md) page shows its memory while it runs.

**Check.** The new run's Activity ends **Complete**.

## :material-memory: `The Worker stopped this run because its memory was nearly exhausted`

**What it means.** While the run was going, 92% or more of the memory the Worker can draw on was in use, most of it by the Worker, so the Worker stopped the run rather than be stopped by the operating system part-way through. The Activity is **Failed with error**, and the message gives the figures. What the run had already saved stays saved, as for any failed run; for an import, that means synchronisation of its Connected System waits for a Full Import, as above. If the run did not stop when asked, the message says the Worker `restarted itself`: it recorded why and restarted, which is what the operating system would otherwise have done without a word. A run that finished while memory was above 85% is **Complete with warning** instead, saying `Memory was low while this ran`.

**How to fix.** Give JIM more memory (the host's, or the Worker container's limit if you set one), or run less at once: a smaller page size on the Run Profile, or fewer Run Profiles in parallel. Then start the Run Profile again.

A run can also fail with `This run ran out of memory and stopped`, with the memory figures. In a container with a memory limit, the Worker can run out at about 75% of that limit, before it reaches the 92% at which it would stop the run itself; the remedy is the same.

**Check.** The new run's Activity ends **Complete**, and the Worker's card on the [Operations](../configuration/operations.md) page no longer reports **Memory low**.

## :material-lifebuoy: Still stuck?

Collect these before asking for help:

- **The Activity's ID** and its status and message, from its page or `Get-JIMActivity -Id <id>`.
- **The Worker's memory** from its card on the [Operations](../configuration/operations.md) page, or `Get-JIMServiceHealth`, with the size of the run that stopped: how many objects, and how many members its largest groups have.
- **The Worker's log from the time of the run:** **Logs** in the portal, or `docker logs jim.worker` (`sudo podman logs jim-worker` on Podman).
- **The host's record of any out-of-memory kill:** `dmesg | grep -i "out of memory"` on the host, which names the process the operating system stopped and how much memory it held.
- **Any crash report and the host's record of the crash:** the `jim-worker-crash-*.crashreport*.json` files in the log volume (`docker exec jim.worker ls /var/log/jim`, then `docker cp jim.worker:/var/log/jim/<file> .`), and `dmesg | grep -i segfault` on the host, which names the library the crash was in.
