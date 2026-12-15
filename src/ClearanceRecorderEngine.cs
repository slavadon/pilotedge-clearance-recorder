using System;
using System.Collections.Generic;

namespace PilotEdgeClearanceRecorder
{
    public sealed class MemoryBlock
    {
        public int SequenceId { get; private set; }
        public DateTime RecordedAtUtc { get; private set; }
        public int SampleRate { get; private set; }
        public float[] Samples { get; private set; }

        public double DurationSeconds
        {
            get { return SampleRate > 0 ? (double)Samples.Length / SampleRate : 0.0; }
        }

        public MemoryBlock(int sequenceId, DateTime recordedAtUtc, int sampleRate, float[] samples)
        {
            SequenceId = sequenceId;
            RecordedAtUtc = recordedAtUtc;
            SampleRate = sampleRate;
            Samples = samples;
        }
    }

    public sealed class PlayRequestEventArgs : EventArgs
    {
        public MemoryBlock Block { get; private set; }
        public int BlockIndexFromLatest { get; private set; } // 0 = latest, 1 = previous, etc.
        public int TotalBlocks { get; private set; }

        public PlayRequestEventArgs(MemoryBlock block, int blockIndexFromLatest, int totalBlocks)
        {
            Block = block;
            BlockIndexFromLatest = blockIndexFromLatest;
            TotalBlocks = totalBlocks;
        }
    }

    public enum StopReason
    {
        UserStop,
        LiveRxSuppression,
        Completed,
        StepBack,
        BufferCleared
    }

    /// <summary>
    /// Garmin GMA 1347 Digital Clearance Recorder and Player engine.
    ///
    /// - Time-based FIFO memory-block ring buffer (default 2.5 minutes / 150 s of active audio).
    /// - Pre-roll ring buffer so the first syllable of incoming ATC is never clipped.
    /// - Squelch/VAD segmentation into discrete sequential memory blocks.
    /// - Authentic GMA 1347 PLAY controls:
    ///     * Press PLAY once while idle -> plays latest memory block.
    ///     * Press PLAY once while playing -> stops playback.
    ///     * Double-press PLAY within 0.5 s -> steps backward to the preceding memory block.
    ///     * Press MKR/MUTE while playing -> immediately stops playback.
    ///     * Incoming live COM RX -> immediately suppresses playback and records the new block.
    /// - Optional SinglePressStepBack mode for users who prefer single-press backtracking.
    /// </summary>
    public sealed class ClearanceRecorderEngine
    {
        private readonly object _sync = new object();
        private readonly int _sampleRate;

        // Settings
        private double _maxBufferSeconds;
        private double _squelchThresholdLinear;
        private int _silenceHangSamples;
        private int _preRollSamples;
        private int _minBlockSamples;
        private int _doublePressWindowMs;
        private StepBackBehavior _stepBackBehavior;
        private bool _suppressOnLiveRx;

        // Pre-roll circular buffer (mono float32)
        private float[] _preRollBuffer;
        private int _preRollWritePos;
        private int _preRollFilled;

        // Active recording state
        private bool _isRecording;
        private readonly List<float> _activeRecording = new List<float>(48000 * 10);
        private int _consecutiveSilentSamples;
        private int _nextSequenceId = 1;

        // Stored memory blocks (oldest at index 0, newest at Count - 1)
        private readonly List<MemoryBlock> _blocks = new List<MemoryBlock>();
        private long _totalStoredSamples;

        // Playback state
        private bool _isPlaying;
        private int _playingBlockSequenceId = -1;
        private int _currentOffsetFromLatest = -1;
        private long _lastPlayPressTimestampMs = long.MinValue;
        private int _lastStoppedOffsetFromLatest = -1;

        // Telemetry
        private double _currentLevelDb = -96.0;

        public event EventHandler<PlayRequestEventArgs> PlayBlockRequested;
        public event EventHandler<StopReason> StopPlaybackRequested;
        public event EventHandler StateChanged;

        public ClearanceRecorderEngine(int sampleRate, AppSettings settings)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            _sampleRate = sampleRate;
            ApplySettings(settings ?? new AppSettings());
        }

        public int SampleRate { get { return _sampleRate; } }

        public void ApplySettings(AppSettings settings)
        {
            lock (_sync)
            {
                _maxBufferSeconds = Math.Max(10.0, settings.MaxBufferSeconds);
                _squelchThresholdLinear = Math.Pow(10.0, settings.SquelchThresholdDb / 20.0);
                _silenceHangSamples = Math.Max(1, (int)(_sampleRate * (settings.SilenceHangMs / 1000.0)));
                _preRollSamples = Math.Max(1, (int)(_sampleRate * (settings.PreRollMs / 1000.0)));
                _minBlockSamples = Math.Max(1, (int)(_sampleRate * (settings.MinBlockDurationMs / 1000.0)));
                _doublePressWindowMs = Math.Max(150, settings.DoublePressWindowMs);
                _stepBackBehavior = settings.StepBackMode;
                _suppressOnLiveRx = settings.SuppressOnLiveRx;

                if (_preRollBuffer == null || _preRollBuffer.Length != _preRollSamples)
                {
                    _preRollBuffer = new float[_preRollSamples];
                    _preRollWritePos = 0;
                    _preRollFilled = 0;
                }

                EnforceTimeBasedFifoLocked();
            }
            RaiseStateChanged();
        }

        public bool IsRecording { get { lock (_sync) return _isRecording; } }
        public bool IsPlaying { get { lock (_sync) return _isPlaying; } }
        public double CurrentLevelDb { get { lock (_sync) return _currentLevelDb; } }
        public double TotalStoredSeconds { get { lock (_sync) return (double)_totalStoredSamples / _sampleRate; } }
        public double MaxBufferSeconds { get { lock (_sync) return _maxBufferSeconds; } }
        public int BlockCount { get { lock (_sync) return _blocks.Count; } }
        public int PlayingBlockSequenceId { get { lock (_sync) return _isPlaying ? _playingBlockSequenceId : -1; } }

        public List<MemoryBlock> GetBlocksSnapshot()
        {
            lock (_sync)
            {
                return new List<MemoryBlock>(_blocks);
            }
        }

        public void ProcessIncomingAudio(float[] monoSamples, int count, DateTime? utcNow = null)
        {
            if (monoSamples == null || count <= 0) return;

            double sumSq = 0.0;
            for (int i = 0; i < count; i++)
            {
                float s = monoSamples[i];
                sumSq += s * s;
            }
            double rms = Math.Sqrt(sumSq / count);
            double levelDb = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -96.0;

            bool shouldSuppressPlayback = false;
            bool stateChanged = false;

            lock (_sync)
            {
                _currentLevelDb = levelDb;
                bool activeSignal = rms >= _squelchThresholdLinear;

                if (activeSignal)
                {
                    if (_isPlaying && _suppressOnLiveRx)
                    {
                        _isPlaying = false;
                        _playingBlockSequenceId = -1;
                        _currentOffsetFromLatest = -1;
                        _lastStoppedOffsetFromLatest = -1;
                        shouldSuppressPlayback = true;
                        stateChanged = true;
                    }

                    if (!_isRecording)
                    {
                        _isRecording = true;
                        _activeRecording.Clear();
                        CopyPreRollIntoActiveLocked();
                        _consecutiveSilentSamples = 0;
                        stateChanged = true;
                    }
                    else
                    {
                        _consecutiveSilentSamples = 0;
                    }

                    AppendToActiveLocked(monoSamples, count);

                    long maxSingleBlockSamples = (long)(_maxBufferSeconds * _sampleRate);
                    if (_activeRecording.Count >= maxSingleBlockSamples)
                    {
                        CommitActiveRecordingLocked(utcNow ?? DateTime.UtcNow, false);
                        stateChanged = true;
                    }
                }
                else
                {
                    if (_isRecording)
                    {
                        AppendToActiveLocked(monoSamples, count);
                        _consecutiveSilentSamples += count;

                        if (_consecutiveSilentSamples >= _silenceHangSamples)
                        {
                            CommitActiveRecordingLocked(utcNow ?? DateTime.UtcNow, true);
                            stateChanged = true;
                        }
                    }

                    WritePreRollLocked(monoSamples, count);
                }
            }

            if (shouldSuppressPlayback)
            {
                var stopHandler = StopPlaybackRequested;
                if (stopHandler != null) stopHandler(this, StopReason.LiveRxSuppression);
            }
            if (stateChanged)
            {
                RaiseStateChanged();
            }
        }

        public void OnPlayPressed(long nowMs)
        {
            PlayRequestEventArgs playArgs = null;
            StopReason? stopReason = null;

            lock (_sync)
            {
                if (_isRecording && _consecutiveSilentSamples == 0 && _suppressOnLiveRx)
                {
                    return;
                }

                if (_blocks.Count == 0)
                {
                    return;
                }

                long elapsedSinceLastPress = _lastPlayPressTimestampMs == long.MinValue
                    ? long.MaxValue
                    : nowMs - _lastPlayPressTimestampMs;
                _lastPlayPressTimestampMs = nowMs;

                if (_stepBackBehavior == StepBackBehavior.SinglePressStepBack)
                {
                    if (!_isPlaying)
                    {
                        playArgs = StartPlaybackAtOffsetLocked(0);
                    }
                    else
                    {
                        int nextOffset = _currentOffsetFromLatest + 1;
                        if (nextOffset < _blocks.Count)
                        {
                            stopReason = StopReason.StepBack;
                            playArgs = StartPlaybackAtOffsetLocked(nextOffset);
                        }
                        else
                        {
                            _isPlaying = false;
                            _playingBlockSequenceId = -1;
                            _currentOffsetFromLatest = -1;
                            _lastStoppedOffsetFromLatest = -1;
                            stopReason = StopReason.UserStop;
                        }
                    }
                }
                else
                {
                    if (_isPlaying)
                    {
                        _lastStoppedOffsetFromLatest = _currentOffsetFromLatest;
                        _isPlaying = false;
                        _playingBlockSequenceId = -1;
                        _currentOffsetFromLatest = -1;
                        stopReason = StopReason.UserStop;
                    }
                    else
                    {
                        int targetOffset = 0;
                        if (_lastStoppedOffsetFromLatest >= 0 && elapsedSinceLastPress <= _doublePressWindowMs)
                        {
                            int prevOffset = _lastStoppedOffsetFromLatest + 1;
                            targetOffset = prevOffset < _blocks.Count ? prevOffset : _blocks.Count - 1;
                        }

                        _lastStoppedOffsetFromLatest = -1;
                        playArgs = StartPlaybackAtOffsetLocked(targetOffset);
                    }
                }
            }

            if (stopReason.HasValue)
            {
                var stopHandler = StopPlaybackRequested;
                if (stopHandler != null) stopHandler(this, stopReason.Value);
            }
            if (playArgs != null)
            {
                var playHandler = PlayBlockRequested;
                if (playHandler != null) playHandler(this, playArgs);
            }
            RaiseStateChanged();
        }

        public void OnStepBackPressed()
        {
            PlayRequestEventArgs playArgs = null;
            bool wasPlaying = false;

            lock (_sync)
            {
                if (_blocks.Count == 0) return;

                int nextOffset;
                if (_isPlaying)
                {
                    wasPlaying = true;
                    nextOffset = Math.Min(_currentOffsetFromLatest + 1, _blocks.Count - 1);
                }
                else
                {
                    nextOffset = Math.Min(1, _blocks.Count - 1);
                }

                playArgs = StartPlaybackAtOffsetLocked(nextOffset);
            }

            if (wasPlaying)
            {
                var stopHandler = StopPlaybackRequested;
                if (stopHandler != null) stopHandler(this, StopReason.StepBack);
            }
            if (playArgs != null)
            {
                var playHandler = PlayBlockRequested;
                if (playHandler != null) playHandler(this, playArgs);
            }
            RaiseStateChanged();
        }

        public void PlayBlockBySequenceId(int sequenceId)
        {
            PlayRequestEventArgs playArgs = null;
            bool wasPlaying = false;

            lock (_sync)
            {
                int idx = _blocks.FindIndex(b => b.SequenceId == sequenceId);
                if (idx < 0) return;

                wasPlaying = _isPlaying;
                int offsetFromLatest = (_blocks.Count - 1) - idx;
                playArgs = StartPlaybackAtOffsetLocked(offsetFromLatest);
            }

            if (wasPlaying)
            {
                var stopHandler = StopPlaybackRequested;
                if (stopHandler != null) stopHandler(this, StopReason.StepBack);
            }
            if (playArgs != null)
            {
                var playHandler = PlayBlockRequested;
                if (playHandler != null) playHandler(this, playArgs);
            }
            RaiseStateChanged();
        }

        public void OnStopPressed()
        {
            bool shouldStop = false;
            lock (_sync)
            {
                if (_isPlaying)
                {
                    _isPlaying = false;
                    _playingBlockSequenceId = -1;
                    _currentOffsetFromLatest = -1;
                    _lastStoppedOffsetFromLatest = -1;
                    shouldStop = true;
                }
            }

            if (shouldStop)
            {
                var stopHandler = StopPlaybackRequested;
                if (stopHandler != null) stopHandler(this, StopReason.UserStop);
                RaiseStateChanged();
            }
        }

        public void NotifyPlaybackCompleted(int blockSequenceId)
        {
            bool changed = false;
            lock (_sync)
            {
                if (_isPlaying && _playingBlockSequenceId == blockSequenceId)
                {
                    _isPlaying = false;
                    _playingBlockSequenceId = -1;
                    _currentOffsetFromLatest = -1;
                    changed = true;
                }
            }
            if (changed)
            {
                RaiseStateChanged();
            }
        }

        public void ClearAllBlocks()
        {
            bool wasPlaying = false;
            lock (_sync)
            {
                wasPlaying = _isPlaying;
                _isPlaying = false;
                _playingBlockSequenceId = -1;
                _currentOffsetFromLatest = -1;
                _lastStoppedOffsetFromLatest = -1;
                _isRecording = false;
                _activeRecording.Clear();
                _consecutiveSilentSamples = 0;
                _blocks.Clear();
                _totalStoredSamples = 0;
            }

            if (wasPlaying)
            {
                var stopHandler = StopPlaybackRequested;
                if (stopHandler != null) stopHandler(this, StopReason.BufferCleared);
            }
            RaiseStateChanged();
        }

        public void InjectSyntheticBlock(float[] monoSamples, DateTime? utcNow = null)
        {
            if (monoSamples == null || monoSamples.Length == 0) return;
            lock (_sync)
            {
                var copy = new float[monoSamples.Length];
                Array.Copy(monoSamples, copy, monoSamples.Length);
                var block = new MemoryBlock(_nextSequenceId++, utcNow ?? DateTime.UtcNow, _sampleRate, copy);
                _blocks.Add(block);
                _totalStoredSamples += copy.Length;
                EnforceTimeBasedFifoLocked();
            }
            RaiseStateChanged();
        }

        private PlayRequestEventArgs StartPlaybackAtOffsetLocked(int offsetFromLatest)
        {
            int idx = (_blocks.Count - 1) - offsetFromLatest;
            if (idx < 0) idx = 0;
            if (idx >= _blocks.Count) return null;

            var block = _blocks[idx];
            _isPlaying = true;
            _playingBlockSequenceId = block.SequenceId;
            _currentOffsetFromLatest = offsetFromLatest;
            return new PlayRequestEventArgs(block, offsetFromLatest, _blocks.Count);
        }

        private void CommitActiveRecordingLocked(DateTime utcNow, bool trimTrailingSilence)
        {
            _isRecording = false;

            int validLength = _activeRecording.Count;
            if (trimTrailingSilence)
            {
                int keepTail = Math.Min(_consecutiveSilentSamples, (int)(_sampleRate * 0.12));
                int trim = Math.Max(0, _consecutiveSilentSamples - keepTail);
                validLength = Math.Max(0, validLength - trim);
            }

            _consecutiveSilentSamples = 0;

            if (validLength >= _minBlockSamples)
            {
                var samples = new float[validLength];
                _activeRecording.CopyTo(0, samples, 0, validLength);

                var block = new MemoryBlock(_nextSequenceId++, utcNow, _sampleRate, samples);
                _blocks.Add(block);
                _totalStoredSamples += samples.Length;

                EnforceTimeBasedFifoLocked();
            }

            _activeRecording.Clear();
        }

        private void EnforceTimeBasedFifoLocked()
        {
            long maxSamples = (long)(_maxBufferSeconds * _sampleRate);
            while (_blocks.Count > 1 && _totalStoredSamples > maxSamples)
            {
                var oldest = _blocks[0];
                _blocks.RemoveAt(0);
                _totalStoredSamples -= oldest.Samples.Length;
            }
            if (_totalStoredSamples < 0) _totalStoredSamples = 0;
        }

        private void AppendToActiveLocked(float[] samples, int count)
        {
            for (int i = 0; i < count; i++)
            {
                _activeRecording.Add(samples[i]);
            }
        }

        private void WritePreRollLocked(float[] samples, int count)
        {
            int len = _preRollBuffer.Length;
            if (count >= len)
            {
                Array.Copy(samples, count - len, _preRollBuffer, 0, len);
                _preRollWritePos = 0;
                _preRollFilled = len;
                return;
            }

            int firstPart = Math.Min(count, len - _preRollWritePos);
            Array.Copy(samples, 0, _preRollBuffer, _preRollWritePos, firstPart);
            int remaining = count - firstPart;
            if (remaining > 0)
            {
                Array.Copy(samples, firstPart, _preRollBuffer, 0, remaining);
            }

            _preRollWritePos = (_preRollWritePos + count) % len;
            _preRollFilled = Math.Min(len, _preRollFilled + count);
        }

        private void CopyPreRollIntoActiveLocked()
        {
            if (_preRollFilled <= 0) return;

            int len = _preRollBuffer.Length;
            int start = (_preRollWritePos - _preRollFilled + len) % len;
            int firstPart = Math.Min(_preRollFilled, len - start);
            for (int i = 0; i < firstPart; i++)
            {
                _activeRecording.Add(_preRollBuffer[start + i]);
            }
            int remaining = _preRollFilled - firstPart;
            for (int i = 0; i < remaining; i++)
            {
                _activeRecording.Add(_preRollBuffer[i]);
            }
            _preRollFilled = 0;
            _preRollWritePos = 0;
        }

        private void RaiseStateChanged()
        {
            var handler = StateChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }
    }
}
