using System;
using System.Collections.Generic;
using PilotEdgeClearanceRecorder;

internal static class EngineTests
{
    private const int SampleRate = 1000;
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        Run("1. Pre-roll + squelch segmentation + stray click rejection", TestSegmentationAndPreRoll);
        Run("2. Time-based 150s FIFO ring buffer (oldest blocks evicted first)", TestTimeBasedFifo);
        Run("3. Authentic GMA 1347 PLAY (1x play, 1x stop, double-press <=500ms step back)", TestAuthenticGma1347Play);
        Run("4. Single-Press Step-Back mode", TestSinglePressStepBack);
        Run("5. MKR/MUTE stop & buffer clear", TestStopAndClear);
        Run("6. Live-RX suppression interrupts replay and records incoming ATC", TestLiveRxSuppression);

        Console.WriteLine();
        Console.WriteLine("TOTAL: " + _passed + " passed, " + _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine("[PASS] " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("[FAIL] " + name + ": " + ex.Message);
        }
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }

    private static float[] MakeTone(int samples, float amp = 0.25f)
    {
        var arr = new float[samples];
        for (int i = 0; i < samples; i++)
            arr[i] = amp * (float)Math.Sin(2.0 * Math.PI * 100.0 * i / SampleRate);
        return arr;
    }

    private static float[] MakeSilence(int samples) { return new float[samples]; }

    private static void FeedInChunks(ClearanceRecorderEngine engine, float[] data, int chunkSize = 20)
    {
        var chunk = new float[chunkSize];
        for (int off = 0; off < data.Length; off += chunkSize)
        {
            int n = Math.Min(chunkSize, data.Length - off);
            Array.Copy(data, off, chunk, 0, n);
            engine.ProcessIncomingAudio(chunk, n);
        }
    }

    private static void TestSegmentationAndPreRoll()
    {
        var cfg = new AppSettings
        {
            SquelchThresholdDb = -40.0,
            PreRollMs = 200,
            SilenceHangMs = 500,
            MinBlockDurationMs = 400
        };
        var eng = new ClearanceRecorderEngine(SampleRate, cfg);

        FeedInChunks(eng, MakeTone(300, 0.002f));
        Assert(eng.BlockCount == 0 && !eng.IsRecording, "Should not trigger on below-squelch noise");

        var cfgStrict = new AppSettings
        {
            SquelchThresholdDb = -40.0,
            PreRollMs = 100,
            SilenceHangMs = 500,
            MinBlockDurationMs = 350
        };
        var eng2 = new ClearanceRecorderEngine(SampleRate, cfgStrict);
        FeedInChunks(eng2, MakeSilence(200));
        FeedInChunks(eng2, MakeTone(60, 0.3f));
        FeedInChunks(eng2, MakeSilence(600));
        Assert(eng2.BlockCount == 0, "Short click should be rejected, got " + eng2.BlockCount + " blocks");

        FeedInChunks(eng, MakeTone(1000, 0.3f));
        Assert(eng.IsRecording, "Should be actively recording during tone");
        FeedInChunks(eng, MakeSilence(600));
        Assert(!eng.IsRecording, "Should close block after silence hang time");
        Assert(eng.BlockCount == 1, "Expected 1 block, got " + eng.BlockCount);
        var blocks = eng.GetBlocksSnapshot();
        Assert(blocks[0].DurationSeconds >= 1.15 && blocks[0].DurationSeconds <= 1.45,
            "Unexpected block duration " + blocks[0].DurationSeconds.ToString("F2") + "s");
    }

    private static void TestTimeBasedFifo()
    {
        var cfg = new AppSettings { MaxBufferSeconds = 150.0 };
        var eng = new ClearanceRecorderEngine(SampleRate, cfg);

        for (int i = 1; i <= 6; i++)
        {
            eng.InjectSyntheticBlock(MakeTone(30 * SampleRate));
        }

        Assert(eng.BlockCount == 5, "Expected 5 blocks (150s), got " + eng.BlockCount);
        Assert(Math.Abs(eng.TotalStoredSeconds - 150.0) < 0.01, "Expected 150s total, got " + eng.TotalStoredSeconds);
        var blocks = eng.GetBlocksSnapshot();
        Assert(blocks[0].SequenceId == 2 && blocks[4].SequenceId == 6, "Expected FIFO blocks #2..#6");

        eng.InjectSyntheticBlock(MakeTone(10 * SampleRate));
        Assert(eng.BlockCount == 5, "Expected 5 blocks (130s), got " + eng.BlockCount);
        Assert(Math.Abs(eng.TotalStoredSeconds - 130.0) < 0.01, "Expected 130s total, got " + eng.TotalStoredSeconds);
        blocks = eng.GetBlocksSnapshot();
        Assert(blocks[0].SequenceId == 3 && blocks[4].SequenceId == 7, "Expected oldest block #2 evicted");
    }

    private static void TestAuthenticGma1347Play()
    {
        var cfg = new AppSettings
        {
            StepBackMode = StepBackBehavior.AuthenticDoublePress,
            DoublePressWindowMs = 500
        };
        var eng = new ClearanceRecorderEngine(SampleRate, cfg);
        eng.InjectSyntheticBlock(MakeTone(2000)); // #1
        eng.InjectSyntheticBlock(MakeTone(2000)); // #2
        eng.InjectSyntheticBlock(MakeTone(2000)); // #3

        eng.OnPlayPressed(1000);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 3, "Press 1 should play latest block #3");

        eng.OnPlayPressed(2000);
        Assert(!eng.IsPlaying, "First press of double-press stops #3 immediately");
        eng.OnPlayPressed(2250);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 2, "Double-press should step back to #2");

        eng.OnPlayPressed(3000);
        eng.OnPlayPressed(3300);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 1, "Second double-press should step back to #1");

        eng.OnPlayPressed(4000);
        Assert(!eng.IsPlaying, "Single press while playing must stop");
        eng.OnPlayPressed(5000);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 3, "After >500ms pause, PLAY must restart at latest #3");
    }

    private static void TestSinglePressStepBack()
    {
        var cfg = new AppSettings { StepBackMode = StepBackBehavior.SinglePressStepBack };
        var eng = new ClearanceRecorderEngine(SampleRate, cfg);
        eng.InjectSyntheticBlock(MakeTone(1000)); // #1
        eng.InjectSyntheticBlock(MakeTone(1000)); // #2

        eng.OnPlayPressed(1000);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 2, "Should start at #2");
        eng.OnPlayPressed(2000);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 1, "Single press while playing should step back to #1");
        eng.OnPlayPressed(3000);
        Assert(!eng.IsPlaying, "Pressing past oldest block should stop playback");
    }

    private static void TestStopAndClear()
    {
        var eng = new ClearanceRecorderEngine(SampleRate, new AppSettings());
        eng.InjectSyntheticBlock(MakeTone(1500));
        StopReason? lastStop = null;
        eng.StopPlaybackRequested += (s, r) => lastStop = r;

        eng.OnPlayPressed(1000);
        Assert(eng.IsPlaying, "Should be playing");
        eng.OnStopPressed();
        Assert(!eng.IsPlaying && lastStop == StopReason.UserStop, "MKR/MUTE stop should halt playback");

        eng.OnPlayPressed(2000);
        eng.ClearAllBlocks();
        Assert(!eng.IsPlaying && eng.BlockCount == 0 && lastStop == StopReason.BufferCleared, "Clear must stop playback and empty buffer");
    }

    private static void TestLiveRxSuppression()
    {
        var cfg = new AppSettings
        {
            SquelchThresholdDb = -40.0,
            PreRollMs = 100,
            SilenceHangMs = 400,
            MinBlockDurationMs = 300,
            SuppressOnLiveRx = true
        };
        var eng = new ClearanceRecorderEngine(SampleRate, cfg);
        eng.InjectSyntheticBlock(MakeTone(2000)); // #1

        StopReason? stopReason = null;
        eng.StopPlaybackRequested += (s, r) => stopReason = r;

        eng.OnPlayPressed(1000);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 1, "Should be replaying #1");

        FeedInChunks(eng, MakeTone(800, 0.35f), 20);
        Assert(!eng.IsPlaying, "Incoming live ATC MUST immediately suppress playback");
        Assert(stopReason == StopReason.LiveRxSuppression, "Expected LiveRxSuppression");
        Assert(eng.IsRecording, "Engine should be recording the incoming live ATC");

        FeedInChunks(eng, MakeSilence(500), 20);
        Assert(!eng.IsRecording && eng.BlockCount == 2, "Expected 2 blocks after live RX ends");

        eng.OnPlayPressed(5000);
        Assert(eng.IsPlaying && eng.PlayingBlockSequenceId == 2, "PLAY after live RX must replay the new block #2");
    }
}
