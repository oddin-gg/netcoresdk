package com.oddin.oddsfeedsdk.internal.recovery;

import com.oddin.oddsfeedsdk.internal.clock.FeedClock;
import com.oddin.oddsfeedsdk.internal.producer.Producers;
import com.oddin.oddsfeedsdk.mq.MessageInterest;
import com.oddin.oddsfeedsdk.schema.utils.URN;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.time.Duration;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Random;
import java.util.concurrent.CompletableFuture;
import org.jspecify.annotations.Nullable;

/**
 * Writes the three recovery traces the .NET tests replay: the same machine, the same clock and the
 * same calls as the Java tests' Harness, with every outbox call and recovery event recorded.
 */
public final class TraceWriter {

    private TraceWriter() {}

    public static void main(String[] args) throws IOException {
        if (args.length != 2) {
            System.err.println("usage: TraceWriter <output directory> <commit>");
            System.exit(1);
            return;
        }
        Path outputDirectory = Path.of(args[0]);
        String commit = args[1];

        // Build every trace before writing anything, so a missing request leaves no file behind.
        Map<String, String> files = new LinkedHashMap<>();
        files.put("open-and-first-recovery", openAndFirstRecovery(commit));
        files.put("lost-snapshot-complete", lostSnapshotComplete(commit));
        files.put("connection-loss", connectionLoss(commit));

        Files.createDirectories(outputDirectory);
        List<Path> temporary = new ArrayList<>();
        try {
            for (Map.Entry<String, String> entry : files.entrySet()) {
                Path file = Files.createTempFile(outputDirectory, entry.getKey() + ".", ".tmp");
                temporary.add(file);
                Files.writeString(file, entry.getValue(), StandardCharsets.UTF_8);
            }
            int index = 0;
            for (String scenario : files.keySet()) {
                Files.move(
                        temporary.get(index++),
                        outputDirectory.resolve(scenario + ".txt"),
                        StandardCopyOption.REPLACE_EXISTING,
                        StandardCopyOption.ATOMIC_MOVE);
            }
        } finally {
            for (Path file : temporary) {
                Files.deleteIfExists(file);
            }
        }
    }

    private static String openAndFirstRecovery(String commit) {
        Trace trace = new Trace();
        trace.step("two sessions open", () -> {
            trace.open(1, MessageInterest.ALL);
            trace.open(2, MessageInterest.LIVE_ONLY);
        });
        trace.step("start and connection up", () -> {
            trace.machine.start();
            trace.machine.connectionUp();
        });
        trace.step("alive of producer 1", () -> trace.alive(Harness.PRE));
        trace.step("alive of producer 2", () -> trace.alive(Harness.LIVE));
        trace.step("both requests accepted", () -> {
            trace.accept(trace.lastSnapshot(Harness.PRE).requestId());
            trace.accept(trace.lastSnapshot(Harness.LIVE).requestId());
        });
        trace.step(
                "snapshot complete of producer 1 in session 1",
                () -> trace.snapshotComplete(1, Harness.PRE, trace.lastSnapshot(Harness.PRE).requestId()));
        trace.step(
                "snapshot complete of producer 2 in session 1",
                () -> trace.snapshotComplete(1, Harness.LIVE, trace.lastSnapshot(Harness.LIVE).requestId()));
        trace.step(
                "snapshot complete of producer 2 in session 2",
                () -> trace.snapshotComplete(2, Harness.LIVE, trace.lastSnapshot(Harness.LIVE).requestId()));
        trace.step("thirty seconds with alives", () -> trace.runWithAlives(30));
        return trace.render("open-and-first-recovery", commit);
    }

    private static String lostSnapshotComplete(String commit) {
        Trace trace = new Trace();
        trace.step("one session open and connected", () -> {
            trace.open(1, MessageInterest.ALL);
            trace.machine.start();
            trace.machine.connectionUp();
        });
        trace.step("alives of both producers", () -> {
            trace.alive(Harness.PRE);
            trace.alive(Harness.LIVE);
        });
        trace.step("both requests accepted", () -> {
            trace.accept(trace.lastSnapshot(Harness.PRE).requestId());
            trace.accept(trace.lastSnapshot(Harness.LIVE).requestId());
        });
        long firstLiveRequest = trace.lastSnapshot(Harness.LIVE).requestId();
        trace.step(
                "snapshot complete of producer 1",
                () -> trace.snapshotComplete(1, Harness.PRE, trace.lastSnapshot(Harness.PRE).requestId()));
        trace.step("four minutes with alives", () -> trace.runWithAlives(240));
        trace.step("two more minutes with alives", () -> trace.runWithAlives(120));
        trace.step(
                "the new request accepted",
                () -> trace.accept(trace.lastSnapshot(Harness.LIVE).requestId()));
        trace.step(
                "late snapshot complete of the first request",
                () -> trace.snapshotComplete(1, Harness.LIVE, firstLiveRequest));
        trace.step(
                "snapshot complete of the new request",
                () -> trace.snapshotComplete(1, Harness.LIVE, trace.lastSnapshot(Harness.LIVE).requestId()));
        trace.step("thirty seconds with alives", () -> trace.runWithAlives(30));
        return trace.render("lost-snapshot-complete", commit);
    }

    private static String connectionLoss(String commit) {
        Trace trace = new Trace();
        trace.step("both producers up", () -> {
            trace.open(1, MessageInterest.ALL);
            trace.machine.start();
            trace.machine.connectionUp();
            trace.alive(Harness.PRE);
            trace.alive(Harness.LIVE);
            trace.accept(trace.lastSnapshot(Harness.PRE).requestId());
            trace.accept(trace.lastSnapshot(Harness.LIVE).requestId());
            trace.snapshotComplete(1, Harness.PRE, trace.lastSnapshot(Harness.PRE).requestId());
            trace.snapshotComplete(1, Harness.LIVE, trace.lastSnapshot(Harness.LIVE).requestId());
        });
        trace.step("thirty seconds with alives", () -> trace.runWithAlives(30));
        trace.step("connection down", () -> trace.machine.connectionDown());
        trace.step("five seconds without a connection", () -> trace.runWithoutAlives(5));
        trace.step("connection up", () -> trace.machine.connectionUp());
        trace.step("alives of both producers", () -> {
            trace.alive(Harness.PRE);
            trace.alive(Harness.LIVE);
        });
        trace.step("both new requests accepted", () -> {
            trace.accept(trace.lastSnapshot(Harness.PRE).requestId());
            trace.accept(trace.lastSnapshot(Harness.LIVE).requestId());
        });
        trace.step(
                "snapshot complete of producer 1",
                () -> trace.snapshotComplete(1, Harness.PRE, trace.lastSnapshot(Harness.PRE).requestId()));
        trace.step(
                "snapshot complete of producer 2",
                () -> trace.snapshotComplete(1, Harness.LIVE, trace.lastSnapshot(Harness.LIVE).requestId()));
        trace.step("thirty seconds with alives", () -> trace.runWithAlives(30));
        return trace.render("connection-loss", commit);
    }

    private static String statusLine(String kind, ProducerStatusChange change) {
        return kind + " producer=" + change.producerId()
                + " down=" + change.down()
                + " delayed=" + change.delayed()
                + " cause=" + kebab(change.cause().name())
                + " reason=" + kebab(change.reason().name())
                + " at=" + change.timestamp();
    }

    private static String kebab(String constant) {
        return constant.toLowerCase(Locale.ROOT).replace('_', '-');
    }

    private static final class Trace {
        final Harness.Clock clock = new Harness.Clock();
        final long startMillis = Harness.START.toEpochMilli();
        final FeedClock feedClock = FeedClock.following(clock);
        final RecoverySettings settings = Harness.settings();
        final Producers producers = new Producers(Harness.list(4320), clock);
        final RecoveryCounters counters = new RecoveryCounters();
        final EventRecoveryStatuses statuses = new EventRecoveryStatuses(feedClock, counters);
        final List<Outbox.Call> calls = new ArrayList<>();
        final List<Integer> sessions = new ArrayList<>();
        final Map<Long, Integer> requestNumbers = new LinkedHashMap<>();
        final List<Step> steps = new ArrayList<>();
        final RecoveryMachine machine;
        private List<String> output;

        Trace() {
            Outbox outbox = new Outbox() {
                @Override
                public void request(Outbox.Call call) {
                    calls.add(call);
                    if (call instanceof Outbox.Call.Snapshot snapshot) {
                        emit("request snapshot #" + number(snapshot.requestId())
                                + " producer=" + snapshot.producerId()
                                + " name=" + snapshot.producer()
                                + " after=" + (snapshot.after() == null
                                        ? "none"
                                        : Long.toString(snapshot.after().toEpochMilli())));
                    } else if (call instanceof Outbox.Call.Event event) {
                        emit("request event #" + number(event.requestId())
                                + " producer=" + event.producerId()
                                + " name=" + event.producer()
                                + " event=" + event.eventId()
                                + " stateful=" + event.stateful());
                    }
                }

                @Override
                public void cancel(long requestId) {
                    emit("cancel #" + number(requestId));
                }

                @Override
                public void reset(int session, long number) {
                    emit("reset session=" + session + " number=" + number);
                }

                @Override
                public void reply(CompletableFuture<@Nullable Long> reply, @Nullable Long requestId) {
                    emit("reply " + (requestId == null ? "none" : "#" + number(requestId)));
                }

                @Override
                public void fail(CompletableFuture<@Nullable Long> reply, RuntimeException failure) {
                    emit("fail");
                }
            };
            RecoveryEvents events = new RecoveryEvents() {
                @Override
                public void producerStatus(ProducerStatusChange change) {
                    emit(statusLine("status", change));
                }

                @Override
                public void producerCause(ProducerStatusChange change) {
                    emit(statusLine("cause", change));
                }

                @Override
                public void eventRecoveryCompleted(long producerId, URN eventId, long requestId) {
                    emit("event-completed producer=" + producerId
                            + " event=" + eventId
                            + " #" + number(requestId));
                }

                @Override
                public int undeliveredCompletions() {
                    return 0;
                }

                @Override
                public void safetyNetReset(int session, long producerId, long ageMillis) {
                    emit("net-reset session=" + session + " producer=" + producerId + " age=" + ageMillis);
                }

                @Override
                public void safetyNetRequestFailed(int session, long producerId, String reason) {
                    emit("net-failed session=" + session + " producer=" + producerId + " reason=" + reason);
                }

                @Override
                public void lagging(int session, boolean lagging) {
                    emit("lagging session=" + session + " value=" + lagging);
                }
            };
            RecoveryMachine built = new RecoveryMachine(
                    producers, settings, outbox, events, feedClock, counters, statuses, new Random(42));
            machine = built;
            producers.listen((id, enabled) -> {
                var at = feedClock.stamp();
                return () -> {
                    if (enabled) {
                        built.producerEnabled(id, producers.enableEpoch(id), at);
                    } else {
                        built.producerDisabled(id, producers.enableEpoch(id), at);
                    }
                };
            });
        }

        void step(String title, Runnable body) {
            output = new ArrayList<>();
            body.run();
            steps.add(new Step(title, output));
            output = null;
        }

        void open(int session, MessageInterest interest) {
            sessions.add(session);
            machine.sessionOpened(new SessionInfo(session, interest, true));
        }

        void alive(long producer) {
            machine.alive(producer, clock.millis(), feedClock.stamp(), true);
        }

        void sessionAlive(int session, long producer) {
            machine.sessionAlive(session, producer, clock.millis(), feedClock.stamp(), true);
        }

        void accept(long requestId) {
            machine.answered(requestId, null);
        }

        void snapshotComplete(int session, long producer, long requestId) {
            machine.snapshotComplete(session, producer, requestId);
        }

        void runWithAlives(int seconds) {
            for (int second = 1; second <= seconds; second++) {
                clock.advance(Duration.ofSeconds(1));
                if (Duration.between(Harness.START, clock.instant()).toSeconds() % 10 == 0) {
                    for (long producer : List.of(Harness.PRE, Harness.LIVE)) {
                        alive(producer);
                        for (int session : sessions) {
                            sessionAlive(session, producer);
                        }
                    }
                }
                machine.tick();
            }
        }

        void runWithoutAlives(int seconds) {
            for (int second = 0; second < seconds; second++) {
                clock.advance(Duration.ofSeconds(1));
                machine.tick();
            }
        }

        Outbox.Call.Snapshot lastSnapshot(long producer) {
            Outbox.Call.Snapshot last = null;
            for (Outbox.Call call : calls) {
                if (call instanceof Outbox.Call.Snapshot snapshot && snapshot.producerId() == producer) {
                    last = snapshot;
                }
            }
            if (last == null) {
                throw new AssertionError("no recovery of producer " + producer + " was asked for");
            }
            return last;
        }

        private void emit(String line) {
            if (output == null) {
                throw new IllegalStateException("output outside a step: " + line);
            }
            output.add("+" + (clock.millis() - startMillis) + " " + line);
        }

        private int number(long requestId) {
            Integer existing = requestNumbers.get(requestId);
            if (existing != null) {
                return existing;
            }
            int next = requestNumbers.size() + 1;
            requestNumbers.put(requestId, next);
            return next;
        }

        String render(String scenario, String commit) {
            StringBuilder text = new StringBuilder();
            text.append("# commit ").append(commit).append('\n');
            text.append("# scenario ").append(scenario).append('\n');
            for (Step step : steps) {
                text.append("== ").append(step.title()).append('\n');
                for (String line : step.lines()) {
                    text.append(line).append('\n');
                }
            }
            text.append("== counters\n");
            appendCounter(text, "requested", counters.requested());
            appendCounter(text, "reissued", counters.reissued());
            appendCounter(text, "failed", counters.failed());
            appendCounter(text, "timed-out", counters.timedOut());
            appendCounter(text, "abandoned", counters.abandoned());
            appendCounter(text, "completed", counters.completed());
            appendCounter(text, "unknown-completions", counters.unknownCompletions());
            appendCounter(text, "unknown-producers", counters.unknownProducers());
            appendCounter(text, "event-requested", counters.eventRequested());
            appendCounter(text, "event-refused", counters.eventRefused());
            appendCounter(text, "event-expired", counters.eventExpired());
            appendCounter(text, "event-abandoned", counters.eventAbandoned());
            appendCounter(text, "event-caller-gone", counters.eventCallerGone());
            appendCounter(text, "event-statuses-dropped", counters.eventStatusesDropped());
            appendCounter(text, "resets", counters.resets());
            appendCounter(text, "reset-dropped", counters.resetDropped());
            appendCounter(text, "reset-requests-failed", counters.resetRequestsFailed());
            appendCounter(text, "facts-dropped", counters.factsDropped());
            appendCounter(text, "facts-failed", counters.factsFailed());
            return text.toString();
        }

        private static void appendCounter(StringBuilder text, String name, long value) {
            text.append(name).append(' ').append(value).append('\n');
        }

        private record Step(String title, List<String> lines) {}
    }
}
