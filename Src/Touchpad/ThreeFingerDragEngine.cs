// MIT License - FluentOsdPro Touchpad Subsystem
// Precision Touchpad Three-Finger Drag Engine:
// 1. Two-Finger Scroll Lockout: active 2-finger scrolling strictly blocks accidental 2->3 finger/bezel touches
//    from hijacking scroll into a drag until fingers lift cleanly off the touchpad.
// 2. Matched-ContactId Multi-Finger Coherent Delta:
//    - 3 matched fingers: Median-of-3 delta completely rejects single-finger capacitive merge/glitch spikes while
//      preserving 100% of genuine fast hand swipes with zero centroid shift on finger add/drop.
//    - 2 matched fingers: Coherent average when moving together, smaller-magnitude delta when one finger spikes.
// 3. Paced Split-Batch Relative Injection:
//    Splits multi-frame wakeup bursts across >= 4ms paced ticks so neither dt -> 0 velocity spikes nor oversized
//    per-packet SmoothMouseXCurve knees are triggered during VS Code/DWM layout hitches.
// 4. Non-Blocking Async Telemetry Monitor ([Touchpad-Monitor] / [Touchpad-Spike]):
//    Tracks actual screen pixel gain, coalesced bursts, rejected capacitive outliers, and finger transitions with
//    zero disk I/O on the real-time WM_INPUT thread.

using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace FluentOsdPro.Touchpad
{
    internal sealed class ThreeFingerDragEngine
    {
        private enum DragPhase
        {
            Idle = 0,
            PendingThree = 1,
            ActiveDrag = 2,
            AwaitingRelay = 3
        }

        private const double BaseMickeysPerMm = 14.50;
        private const double SlowBoostExtraMickeysPerMm = 8.00;
        private const double SlowBoostTaperRangeMm = 1.80;
        private const double StartMoveThresholdMm = 0.16;
        private const double TwoFingerScrollDetectMm = 0.45;
        private const double CancelMoveThresholdMm = 0.16;
        private const double MaxSingleFrameJumpMm = 6.5;
        private const double RigidClusterMaxSpreadMm = 1.35;
        private const double TwoFingerDivergenceThresholdMm = 1.25;
        private const double SlowDragPrevSpeedThresholdMm = 0.75;
        private const double SuddenGlitchSpikeMm = 2.15;
        private const double BorderAntiAccelMaxDeltaMm = 1.25;
        private const double BorderDampingFactor = 0.78;

        private const double EdgeZoneMinNorm = 0.085;
        private const double EdgeZoneMaxNorm = 0.915;
        // 6.8% vertical (~3.9mm on 57.9mm height) & 4.8% horizontal (~4.9mm on 101.6mm width) anti-acceleration border cushion
        private const double BezelPeelMinNormY = 0.068;
        private const double BezelPeelMaxNormY = 0.932;
        private const double BezelPeelMinNormX = 0.048;
        private const double BezelPeelMaxNormX = 0.952;

        // Minimum interval between SendInput(MOUSEEVENTF_MOVE) calls & per-burst split threshold
        private const long MinSendIntervalMs = 4;
        private const int BurstSplitThresholdMickey = 18;
        private const long TwoFingerScrollCooldownMs = 190;
        private const long FourFingerGestureCooldownMs = 220;
        private const long FourFingerLandingGraceMs = 35;
        private const long PendingSilenceTimeoutMs = 75;
        private const long ActiveSilenceSafetyTimeoutMs = 1500;
        private const long RelayGraceDurationMs = 330;
        private const long ThreeFingerLandingGraceMs = 55;

        // Diagnostic monitor thresholds (logged asynchronously off the WM_INPUT thread)
        private const double SpikeMonitorScreenPxThreshold = 52.0;
        private const double SpikeMonitorGainThreshold = 2.65;
        private const double OutlierMonitorThresholdMm = 1.80;

        private DragPhase _phase = DragPhase.Idle;
        private bool _leftDownInjected;
        private bool _isTextSelectionSession;
        private int _lastFingerCountInDrag;

        // 2-finger scroll lockout state
        private bool _twoFingerScrollLockActive;
        private int _twoFingerProbeId = -1;
        private double _twoFingerStartMmX;
        private double _twoFingerStartMmY;
        private long _lastTwoFingerSeenTickMs = -10000;

        // 4-finger gesture (virtual desktop swipe) lockout state
        private bool _fourFingerGestureLockActive;
        private long _lastFourFingerSeenTickMs = -10000;
        private long _pendingThreeEnterTickMs;

        // Matched-ContactId previous frame snapshot (fixed arrays, zero GC allocation)
        private readonly TouchpadFingerPoint[] _prevContacts = new TouchpadFingerPoint[4];
        private int _prevContactCount;
        private readonly double[] _dxScratch = new double[4];
        private readonly double[] _dyScratch = new double[4];
        private double _emaDxMm;
        private double _emaDyMm;
        private double _prevStepSpeedMm;
        private double _lastNormX = 0.5;
        private double _lastNormY = 0.5;

        private double _pendingMmX;
        private double _pendingMmY;
        private double _mickeyCarryX;
        private double _mickeyCarryY;
        private int _batchMickeyX;
        private int _batchMickeyY;
        private int _batchQueuedFrames;
        private long _lastMoveSentTickMs = -10000;

        // Continuous 1-finger external OS pointer movement tracker
        private int _singleFingerContactId = -1;
        private bool _osDrivesSingleFinger;
        private bool _hasLastPostInjectCursorPt;
        private TouchpadNative.POINT _lastPostInjectCursorPt;
        private TouchpadNative.POINT _relayFreezeCursorPt;
        private bool _hasRelayFreezeCursorPt;

        // Session telemetry counters (zero-allocation primitives during active drag)
        private long _sessionStartTickMs;
        private TouchpadNative.POINT _sessionStartCursorPt;
        private int _sessionFrames;
        private int _sessionSentPackets;
        private int _sessionBursts;
        private int _sessionOutliersRejected;
        private int _sessionFingerTransitions;
        private int _sessionOsTakeovers;
        private double _sessionTotalMmX;
        private double _sessionTotalMmY;
        private double _sessionMaxFrameMm;
        private double _sessionMaxStepPx;
        private double _sessionMaxGain;
        private long _lastSpikeLogTickMs = -10000;

        private long _relayTouchStartTickMs;
        private int _relayMaxFingersSeen;

        private int _cancelProbeContactId = -1;
        private double _cancelProbeStartMmX;
        private double _cancelProbeStartMmY;

        private long _lastPacketTickMs;
        private long _phaseDeadlineTickMs;

        public bool IsDragging => _leftDownInjected;

        public int NextTimeoutMs()
        {
            if (!_leftDownInjected && _phase == DragPhase.Idle)
            {
                return -1;
            }

            long now = NowMs();
            int pacedRem = -1;
            if (_phase == DragPhase.ActiveDrag && (_batchMickeyX != 0 || _batchMickeyY != 0))
            {
                long waitPaced = MinSendIntervalMs - (now - _lastMoveSentTickMs);
                pacedRem = waitPaced > 1 ? (int)waitPaced : 1;
            }

            if (_phase == DragPhase.PendingThree)
            {
                long rem = PendingSilenceTimeoutMs - (now - _lastPacketTickMs);
                return rem > 4 ? (int)rem : 4;
            }

            if (_phase == DragPhase.ActiveDrag)
            {
                long rem = ActiveSilenceSafetyTimeoutMs - (now - _lastPacketTickMs);
                int safetyMs = rem > 10 ? (int)Math.Min(500, rem) : 10;
                return (pacedRem > 0 && pacedRem < safetyMs) ? pacedRem : safetyMs;
            }

            if (_phase == DragPhase.AwaitingRelay)
            {
                long rem = _phaseDeadlineTickMs - now;
                if (_relayTouchStartTickMs > 0 && _relayMaxFingersSeen < 3)
                {
                    long landingRem = (_relayTouchStartTickMs + ThreeFingerLandingGraceMs) - now;
                    if (landingRem < rem) rem = landingRem;
                }
                return rem > 4 ? (int)Math.Min(500, rem) : 4;
            }

            return -1;
        }

        public void FlushPendingMove()
        {
            FlushPendingMoveInternal(NowMs(), forceBeforeRelease: false);
        }

        private void FlushPendingMoveInternal(long now, bool forceBeforeRelease)
        {
            if (_batchMickeyX == 0 && _batchMickeyY == 0)
            {
                _batchQueuedFrames = 0;
                return;
            }

            if (_phase != DragPhase.ActiveDrag && !forceBeforeRelease)
            {
                _batchMickeyX = 0;
                _batchMickeyY = 0;
                _batchQueuedFrames = 0;
                return;
            }

            long elapsed = now - _lastMoveSentTickMs;
            if (elapsed < MinSendIntervalMs)
            {
                if (forceBeforeRelease)
                {
                    _batchMickeyX = 0;
                    _batchMickeyY = 0;
                    _batchQueuedFrames = 0;
                }
                return;
            }

            int queuedFrames = _batchQueuedFrames > 0 ? _batchQueuedFrames : 1;
            int sendX = _batchMickeyX;
            int sendY = _batchMickeyY;

            // If multiple WM_INPUT frames queued up during a VS Code/DWM layout hitch, split the accumulated
            // mickeys across 4ms paced ticks instead of dumping a single 2x/3x packet into SmoothMouseXCurve!
            if (!forceBeforeRelease &&
                queuedFrames >= 2 &&
                (Math.Abs(sendX) > BurstSplitThresholdMickey || Math.Abs(sendY) > BurstSplitThresholdMickey))
            {
                _sessionBursts++;
                sendX = (int)Math.Round((double)_batchMickeyX / queuedFrames);
                sendY = (int)Math.Round((double)_batchMickeyY / queuedFrames);
                if (sendX == 0 && _batchMickeyX != 0) sendX = _batchMickeyX > 0 ? 1 : -1;
                if (sendY == 0 && _batchMickeyY != 0) sendY = _batchMickeyY > 0 ? 1 : -1;

                _batchMickeyX -= sendX;
                _batchMickeyY -= sendY;
                _batchQueuedFrames = queuedFrames - 1;
            }
            else
            {
                if (queuedFrames >= 2)
                {
                    _sessionBursts++;
                }
                _batchMickeyX = 0;
                _batchMickeyY = 0;
                _batchQueuedFrames = 0;
            }

            bool hadBeforePt = TouchpadNative.GetCursorPos(out TouchpadNative.POINT beforePt);
            TouchpadNative.SendMoveRelative(sendX, sendY);
            long dtSent = elapsed > 9999 ? -1 : elapsed;
            _lastMoveSentTickMs = now;
            _sessionSentPackets++;

            if (TouchpadNative.GetCursorPos(out TouchpadNative.POINT afterPt))
            {
                _lastPostInjectCursorPt = afterPt;
                _hasLastPostInjectCursorPt = true;

                if (hadBeforePt)
                {
                    double stepDxPx = afterPt.X - beforePt.X;
                    double stepDyPx = afterPt.Y - beforePt.Y;
                    double stepPx = Math.Sqrt((stepDxPx * stepDxPx) + (stepDyPx * stepDyPx));
                    double mickeyMag = Math.Sqrt(((double)sendX * sendX) + ((double)sendY * sendY));
                    double gain = mickeyMag >= 1.0 ? (stepPx / mickeyMag) : 1.0;

                    if (stepPx > _sessionMaxStepPx) _sessionMaxStepPx = stepPx;
                    if (mickeyMag >= 6.0 && gain > _sessionMaxGain) _sessionMaxGain = gain;

                    if ((stepPx >= SpikeMonitorScreenPxThreshold || (mickeyMag >= 8.0 && gain >= SpikeMonitorGainThreshold)) &&
                        (now - _lastSpikeLogTickMs) >= 120)
                    {
                        _lastSpikeLogTickMs = now;
                        Program.LogInfoAsync(string.Format(
                            "[Touchpad-Spike] stepPx={0:F1} ({1},{2}) mickey=({3},{4}) gain={5:F2}x dt={6}ms fingers={7} queued={8}",
                            stepPx,
                            afterPt.X - beforePt.X,
                            afterPt.Y - beforePt.Y,
                            sendX,
                            sendY,
                            gain,
                            dtSent,
                            _lastFingerCountInDrag,
                            queuedFrames));
                    }
                }
            }
        }

        public void OnTimerCheck()
        {
            long now = NowMs();

            if (_phase == DragPhase.ActiveDrag && (_batchMickeyX != 0 || _batchMickeyY != 0))
            {
                FlushPendingMoveInternal(now, forceBeforeRelease: false);
            }

            if (_phase == DragPhase.PendingThree)
            {
                if (now - _lastPacketTickMs >= PendingSilenceTimeoutMs)
                {
                    ResetToIdle(releaseLeftIfDown: true, "PendingTimeout");
                }
                return;
            }

            if (_phase == DragPhase.ActiveDrag)
            {
                if (now - _lastPacketTickMs >= ActiveSilenceSafetyTimeoutMs)
                {
                    HandleAllFingersLifted(now, AppSettings.Current.ThreeFingerReleaseMode);
                }
                return;
            }

            if (_phase == DragPhase.AwaitingRelay)
            {
                if (_relayTouchStartTickMs > 0 &&
                    _relayMaxFingersSeen < 3 &&
                    now - _relayTouchStartTickMs >= ThreeFingerLandingGraceMs)
                {
                    ResetToIdle(releaseLeftIfDown: true, "NonThreeTouchInRelay");
                    return;
                }

                if (now >= _phaseDeadlineTickMs)
                {
                    ResetToIdle(releaseLeftIfDown: true, "RelayExpired");
                }
            }
        }

        public void OnPhysicalMouseClickActivity()
        {
            if (_leftDownInjected || _phase != DragPhase.Idle)
            {
                ResetToIdle(releaseLeftIfDown: true, "PhysicalMouseClick");
            }
        }

        public void OnKeyboardActivityWhileRelay()
        {
            if (_phase == DragPhase.AwaitingRelay)
            {
                ResetToIdle(releaseLeftIfDown: true, "KeyboardCancelRelay");
            }
        }

        public void ForceRelease()
        {
            ResetToIdle(releaseLeftIfDown: true, "ForceRelease");
        }

        public void ProcessFrame(
            List<TouchpadFingerPoint> contacts,
            int sensitivityPercent,
            TouchpadReleaseMode releaseMode)
        {
            long now = NowMs();
            _lastPacketTickMs = now;
            int count = contacts != null ? contacts.Count : 0;
            double scale = Math.Max(0.40, Math.Min(2.20, sensitivityPercent / 100.0));

            if (_phase == DragPhase.Idle)
            {
                ProcessIdleFrame(contacts, count, now);
                return;
            }

            if (_phase == DragPhase.PendingThree)
            {
                if (count != 3)
                {
                    if (count >= 4)
                    {
                        _fourFingerGestureLockActive = true;
                        _lastFourFingerSeenTickMs = now;
                    }
                    else if (count == 2)
                    {
                        _lastTwoFingerSeenTickMs = now;
                        _twoFingerProbeId = contacts[0].ContactId;
                        _twoFingerStartMmX = contacts[0].MmX;
                        _twoFingerStartMmY = contacts[0].MmY;
                    }
                    ResetToIdle(releaseLeftIfDown: false, null);
                    return;
                }

                ProcessPendingThreeFingers(contacts, scale, now);
                return;
            }

            if (_phase == DragPhase.ActiveDrag)
            {
                ProcessActiveDrag(contacts, count, scale, now, releaseMode);
                return;
            }

            if (_phase == DragPhase.AwaitingRelay)
            {
                ProcessAwaitingRelay(contacts, count, now);
            }
        }

        private void ProcessIdleFrame(List<TouchpadFingerPoint> contacts, int count, long now)
        {
            if (count == 0)
            {
                _twoFingerProbeId = -1;
                if (_twoFingerScrollLockActive && now - _lastTwoFingerSeenTickMs >= 85)
                {
                    _twoFingerScrollLockActive = false;
                }
                if (_fourFingerGestureLockActive && now - _lastFourFingerSeenTickMs >= 110)
                {
                    _fourFingerGestureLockActive = false;
                }
                return;
            }

            if (count == 1)
            {
                _twoFingerProbeId = -1;
                if (_twoFingerScrollLockActive && now - _lastTwoFingerSeenTickMs >= TwoFingerScrollCooldownMs)
                {
                    _twoFingerScrollLockActive = false;
                }
                if (_fourFingerGestureLockActive && now - _lastFourFingerSeenTickMs >= FourFingerGestureCooldownMs)
                {
                    _fourFingerGestureLockActive = false;
                }
                return;
            }

            if (count == 2)
            {
                if (_fourFingerGestureLockActive)
                {
                    // Still lifting off from a 4-finger virtual desktop swipe (4->3->2->0)
                    _lastFourFingerSeenTickMs = now;
                    return;
                }

                _lastTwoFingerSeenTickMs = now;
                if (!TryFindContactById(contacts, _twoFingerProbeId, out TouchpadFingerPoint p2))
                {
                    _twoFingerProbeId = contacts[0].ContactId;
                    _twoFingerStartMmX = contacts[0].MmX;
                    _twoFingerStartMmY = contacts[0].MmY;
                }
                else if (!_twoFingerScrollLockActive)
                {
                    double dx = p2.MmX - _twoFingerStartMmX;
                    double dy = p2.MmY - _twoFingerStartMmY;
                    if ((dx * dx) + (dy * dy) >= (TwoFingerScrollDetectMm * TwoFingerScrollDetectMm))
                    {
                        _twoFingerScrollLockActive = true;
                        Program.NotifyUserScrolledFromRawInput("TouchpadTwoFinger");
                    }
                }
                else
                {
                    Program.NotifyUserScrolledFromRawInput("TouchpadTwoFinger");
                }
                return;
            }

            if (count >= 4)
            {
                _fourFingerGestureLockActive = true;
                _lastFourFingerSeenTickMs = now;
                return;
            }

            if (_fourFingerGestureLockActive && (now - _lastFourFingerSeenTickMs) < FourFingerGestureCooldownMs)
            {
                // Ignore trailing 3 fingers during 4-finger virtual desktop swipe lift-off
                _lastFourFingerSeenTickMs = now;
                return;
            }

            if (_twoFingerScrollLockActive && (now - _lastTwoFingerSeenTickMs) < TwoFingerScrollCooldownMs)
            {
                _lastTwoFingerSeenTickMs = now;
                return;
            }

            _fourFingerGestureLockActive = false;
            _twoFingerScrollLockActive = false;
            CapturePrevContacts(contacts);
            UpdateRepresentativeNorm(contacts);
            _pendingMmX = 0.0;
            _pendingMmY = 0.0;
            _pendingThreeEnterTickMs = now;
            _mickeyCarryX = 0.0;
            _mickeyCarryY = 0.0;
            _batchMickeyX = 0;
            _batchMickeyY = 0;
            _batchQueuedFrames = 0;
            _emaDxMm = 0.0;
            _emaDyMm = 0.0;
            _prevStepSpeedMm = 0.0;
            ResetSingleFingerTracker();
            _lastFingerCountInDrag = 3;
            _phase = DragPhase.PendingThree;
        }

        private void ProcessPendingThreeFingers(List<TouchpadFingerPoint> contacts, double scale, long now)
        {
            bool gotDelta = TryComputeCoherentDeltaMm(contacts, now, out double dxMm, out double dyMm);
            CapturePrevContacts(contacts);
            UpdateRepresentativeNorm(contacts);

            if (!gotDelta)
            {
                return;
            }

            _pendingMmX += dxMm;
            _pendingMmY += dyMm;
            if ((now - _pendingThreeEnterTickMs) < FourFingerLandingGraceMs)
            {
                // Brief 35ms landing confirmation window so a 4th finger landing for virtual-desktop swipe never misfires a drag
                return;
            }
            if ((_pendingMmX * _pendingMmX) + (_pendingMmY * _pendingMmY) < (StartMoveThresholdMm * StartMoveThresholdMm))
            {
                return;
            }

            _isTextSelectionSession = TouchpadNative.IsTextIBeamCursorActive();
            TouchpadThreeFingerDragService.SetAwaitingRelayState(false);
            TouchpadThreeFingerDragService.EnsureLeftDownSent();
            _leftDownInjected = true;
            _lastFingerCountInDrag = 3;
            ResetSingleFingerTracker();
            InitSessionMonitor(now);
            if (TouchpadNative.GetCursorPos(out TouchpadNative.POINT startPt))
            {
                _lastPostInjectCursorPt = startPt;
                _sessionStartCursorPt = startPt;
                _hasLastPostInjectCursorPt = true;
            }
            _phase = DragPhase.ActiveDrag;

            double startStepMm = Math.Sqrt((_pendingMmX * _pendingMmX) + (_pendingMmY * _pendingMmY));
            _emaDxMm = _pendingMmX;
            _emaDyMm = _pendingMmY;
            _prevStepSpeedMm = startStepMm;
            _sessionFrames = 1;
            _sessionTotalMmX = _pendingMmX;
            _sessionTotalMmY = _pendingMmY;
            _sessionMaxFrameMm = startStepMm;

            QueueMillimeterDelta(_pendingMmX, _pendingMmY, scale);
            _pendingMmX = 0.0;
            _pendingMmY = 0.0;
            FlushPendingMoveInternal(now, forceBeforeRelease: false);
        }

        private void ProcessActiveDrag(
            List<TouchpadFingerPoint> contacts,
            int count,
            double scale,
            long now,
            TouchpadReleaseMode releaseMode)
        {
            if (count >= 4)
            {
                _fourFingerGestureLockActive = true;
                _lastFourFingerSeenTickMs = now;
                ResetToIdle(releaseLeftIfDown: true, "FourFingers");
                return;
            }

            if (count == 0)
            {
                HandleAllFingersLifted(now, releaseMode);
                return;
            }

            _sessionFrames++;
            if (!_isTextSelectionSession && TouchpadNative.IsTextIBeamCursorActive())
            {
                _isTextSelectionSession = true;
            }

            if (count != _lastFingerCountInDrag)
            {
                _sessionFingerTransitions++;
            }

            if (count == 1)
            {
                ProcessSingleFingerActiveDrag(contacts, scale, now);
                return;
            }

            if (_lastFingerCountInDrag == 1)
            {
                ResetSingleFingerTracker();
                CapturePrevContacts(contacts);
                UpdateRepresentativeNorm(contacts);
                _lastFingerCountInDrag = count;
                return;
            }

            bool gotDelta = TryComputeCoherentDeltaMm(contacts, now, out double dxMm, out double dyMm);
            CapturePrevContacts(contacts);
            UpdateRepresentativeNorm(contacts);
            _lastFingerCountInDrag = count;

            if (!gotDelta)
            {
                return;
            }

            if (AnyContactInBezelZone(contacts))
            {
                dxMm = Math.Max(-BorderAntiAccelMaxDeltaMm, Math.Min(BorderAntiAccelMaxDeltaMm, dxMm * BorderDampingFactor));
                dyMm = Math.Max(-BorderAntiAccelMaxDeltaMm, Math.Min(BorderAntiAccelMaxDeltaMm, dyMm * BorderDampingFactor));
            }

            RecordFrameMm(dxMm, dyMm);
            QueueMillimeterDelta(dxMm, dyMm, scale);
        }

        private void ProcessSingleFingerActiveDrag(List<TouchpadFingerPoint> contacts, double scale, long now)
        {
            TouchpadFingerPoint single = contacts[0];

            if (_lastFingerCountInDrag != 1 || single.ContactId != _singleFingerContactId)
            {
                FlushPendingMoveInternal(now, forceBeforeRelease: false);
                _singleFingerContactId = single.ContactId;
                _osDrivesSingleFinger = false;
                _lastFingerCountInDrag = 1;
                CapturePrevContacts(contacts);
                _lastNormX = single.NormX;
                _lastNormY = single.NormY;
                if (TouchpadNative.GetCursorPos(out TouchpadNative.POINT pt))
                {
                    _lastPostInjectCursorPt = pt;
                    _hasLastPostInjectCursorPt = true;
                }
                return;
            }

            if (!_osDrivesSingleFinger &&
                _hasLastPostInjectCursorPt &&
                TouchpadNative.GetCursorPos(out TouchpadNative.POINT curPt))
            {
                int externalMovePx = Math.Abs(curPt.X - _lastPostInjectCursorPt.X) +
                                     Math.Abs(curPt.Y - _lastPostInjectCursorPt.Y);
                if (externalMovePx >= 2)
                {
                    _osDrivesSingleFinger = true;
                    _sessionOsTakeovers++;
                    _batchMickeyX = 0;
                    _batchMickeyY = 0;
                    _batchQueuedFrames = 0;
                }
            }

            bool gotDelta = TryComputeCoherentDeltaMm(contacts, now, out double dxMm, out double dyMm);
            CapturePrevContacts(contacts);
            _lastNormX = single.NormX;
            _lastNormY = single.NormY;

            if (_osDrivesSingleFinger || !gotDelta)
            {
                return;
            }

            if (IsInExtremeBezelZone(single))
            {
                dxMm = Math.Max(-BorderAntiAccelMaxDeltaMm, Math.Min(BorderAntiAccelMaxDeltaMm, dxMm * BorderDampingFactor));
                dyMm = Math.Max(-BorderAntiAccelMaxDeltaMm, Math.Min(BorderAntiAccelMaxDeltaMm, dyMm * BorderDampingFactor));
            }

            RecordFrameMm(dxMm, dyMm);
            QueueMillimeterDelta(dxMm, dyMm, scale);
        }

        private void ProcessAwaitingRelay(List<TouchpadFingerPoint> contacts, int count, long now)
        {
            if (count >= 4)
            {
                _fourFingerGestureLockActive = true;
                _lastFourFingerSeenTickMs = now;
                ResetToIdle(releaseLeftIfDown: true, "FourFingersInRelay");
                return;
            }

            if (count == 3)
            {
                TouchpadThreeFingerDragService.SetAwaitingRelayState(false);
                CapturePrevContacts(contacts);
                UpdateRepresentativeNorm(contacts);
                _lastFingerCountInDrag = 3;
                _emaDxMm = 0.0;
                _emaDyMm = 0.0;
                _prevStepSpeedMm = 0.0;
                ResetSingleFingerTracker();
                if (TouchpadNative.GetCursorPos(out TouchpadNative.POINT pt))
                {
                    _lastPostInjectCursorPt = pt;
                    _hasLastPostInjectCursorPt = true;
                }
                _relayTouchStartTickMs = 0;
                _relayMaxFingersSeen = 0;
                _phase = DragPhase.ActiveDrag;
                return;
            }

            if (count == 0)
            {
                if (_relayMaxFingersSeen > 0)
                {
                    ResetToIdle(releaseLeftIfDown: true, "TapToDropInRelay");
                    return;
                }
                _relayTouchStartTickMs = 0;
                return;
            }

            if (_hasRelayFreezeCursorPt && TouchpadNative.GetCursorPos(out TouchpadNative.POINT curRelayPt))
            {
                int osMovedDuringRelay = Math.Abs(curRelayPt.X - _relayFreezeCursorPt.X) +
                                         Math.Abs(curRelayPt.Y - _relayFreezeCursorPt.Y);
                if (osMovedDuringRelay >= 2)
                {
                    if (count == 2)
                    {
                        _twoFingerScrollLockActive = true;
                        _lastTwoFingerSeenTickMs = now;
                    }
                    ResetToIdle(releaseLeftIfDown: true, count == 2 ? "TwoFingerScrollCancelRelay" : "OneFingerOsMoveCancelRelay");
                    return;
                }
            }

            if (_relayTouchStartTickMs == 0)
            {
                _relayTouchStartTickMs = now;
                _relayMaxFingersSeen = count;
                LatchCancelProbe(contacts[0]);
                return;
            }

            if (count > _relayMaxFingersSeen)
            {
                _relayMaxFingersSeen = count;
            }

            if (HasCancelProbeMoved(contacts, CancelMoveThresholdMm) ||
                (now - _relayTouchStartTickMs) >= ThreeFingerLandingGraceMs)
            {
                if (count == 2)
                {
                    _twoFingerScrollLockActive = true;
                    _lastTwoFingerSeenTickMs = now;
                }
                ResetToIdle(releaseLeftIfDown: true, count == 2 ? "TwoFingerScrollCancelRelay" : "OneFingerMoveCancelRelay");
            }
        }

        private void HandleAllFingersLifted(long now, TouchpadReleaseMode releaseMode)
        {
            if (!_leftDownInjected)
            {
                ResetToIdle(releaseLeftIfDown: false, null);
                return;
            }

            FlushPendingMoveInternal(now, forceBeforeRelease: true);

            if (releaseMode == TouchpadReleaseMode.InstantRelease)
            {
                ResetToIdle(releaseLeftIfDown: true, "AllLiftedInstant");
                return;
            }

            bool nearEdge = _lastNormX <= EdgeZoneMinNorm ||
                            _lastNormX >= EdgeZoneMaxNorm ||
                            _lastNormY <= EdgeZoneMinNorm ||
                            _lastNormY >= EdgeZoneMaxNorm;

            if (_isTextSelectionSession || nearEdge)
            {
                _phase = DragPhase.AwaitingRelay;
                _phaseDeadlineTickMs = now + RelayGraceDurationMs;
                _relayTouchStartTickMs = 0;
                _relayMaxFingersSeen = 0;
                _cancelProbeContactId = -1;
                _hasRelayFreezeCursorPt = TouchpadNative.GetCursorPos(out _relayFreezeCursorPt);
                TouchpadThreeFingerDragService.SetAwaitingRelayState(true);
                return;
            }

            ResetToIdle(releaseLeftIfDown: true, "AllLiftedCenter");
        }

        private bool TryComputeCoherentDeltaMm(List<TouchpadFingerPoint> contacts, long now, out double dxMm, out double dyMm)
        {
            dxMm = 0.0;
            dyMm = 0.0;
            if (contacts == null || contacts.Count == 0 || _prevContactCount == 0)
            {
                return false;
            }

            int matched = CollectMatchedDeltas(contacts, interiorOnly: true);
            if (matched == 0)
            {
                matched = CollectMatchedDeltas(contacts, interiorOnly: false);
            }

            if (matched == 0)
            {
                return false;
            }

            if (matched >= 3)
            {
                double spreadX = Max3(_dxScratch[0], _dxScratch[1], _dxScratch[2]) -
                                 Min3(_dxScratch[0], _dxScratch[1], _dxScratch[2]);
                double spreadY = Max3(_dyScratch[0], _dyScratch[1], _dyScratch[2]) -
                                 Min3(_dyScratch[0], _dyScratch[1], _dyScratch[2]);

                if (spreadX >= RigidClusterMaxSpreadMm || spreadY >= RigidClusterMaxSpreadMm)
                {
                    // Non-rigid inter-finger tear (e.g. 2 fingers swapped ContactId or capacitively merged):
                    // Median3 fails when 2 of 3 contacts jump together, so pick the contact closest to smooth EMA velocity!
                    _sessionOutliersRejected++;
                    SelectClosestToVelocity(3, out dxMm, out dyMm);

                    if ((spreadX >= OutlierMonitorThresholdMm || spreadY >= OutlierMonitorThresholdMm) &&
                        (now - _lastSpikeLogTickMs) >= 120)
                    {
                        _lastSpikeLogTickMs = now;
                        Program.LogInfoAsync(string.Format(
                            "[Touchpad-Spike] Rejected non-rigid 3-finger tear spread=({0:F2},{1:F2})mm kept=({2:F2},{3:F2})",
                            spreadX, spreadY, dxMm, dyMm));
                    }
                }
                else
                {
                    dxMm = Median3(_dxScratch[0], _dxScratch[1], _dxScratch[2]);
                    dyMm = Median3(_dyScratch[0], _dyScratch[1], _dyScratch[2]);
                }
            }
            else if (matched == 2)
            {
                bool diverged = Math.Abs(_dxScratch[0] - _dxScratch[1]) > TwoFingerDivergenceThresholdMm ||
                                Math.Abs(_dyScratch[0] - _dyScratch[1]) > TwoFingerDivergenceThresholdMm;
                if (diverged)
                {
                    _sessionOutliersRejected++;
                    SelectClosestToVelocity(2, out dxMm, out dyMm);
                }
                else
                {
                    dxMm = 0.5 * (_dxScratch[0] + _dxScratch[1]);
                    dyMm = 0.5 * (_dyScratch[0] + _dyScratch[1]);
                }
            }
            else
            {
                dxMm = _dxScratch[0];
                dyMm = _dyScratch[0];
            }

            // Universal 1-frame spike guard across 1/2/3 fingers:
            // During slow precision dragging (< 0.75mm/frame), absorb an isolated 1-frame hardware jump (> 2.15mm);
            // genuine fast flicks update _prevStepSpeedMm so frame 2+ flows immediately at 100% speed.
            double stepMagSq = (dxMm * dxMm) + (dyMm * dyMm);
            if (_prevStepSpeedMm < SlowDragPrevSpeedThresholdMm &&
                stepMagSq > (SuddenGlitchSpikeMm * SuddenGlitchSpikeMm))
            {
                _sessionOutliersRejected++;
                _prevStepSpeedMm = Math.Sqrt(stepMagSq);
                dxMm = 0.0;
                dyMm = 0.0;
                return false;
            }

            if (Math.Abs(dxMm) > MaxSingleFrameJumpMm || Math.Abs(dyMm) > MaxSingleFrameJumpMm)
            {
                _sessionOutliersRejected++;
                dxMm = 0.0;
                dyMm = 0.0;
                return false;
            }

            _prevStepSpeedMm = Math.Sqrt(stepMagSq);
            _emaDxMm = (_emaDxMm * 0.55) + (dxMm * 0.45);
            _emaDyMm = (_emaDyMm * 0.55) + (dyMm * 0.45);
            return true;
        }

        private int CollectMatchedDeltas(List<TouchpadFingerPoint> contacts, bool interiorOnly)
        {
            int matched = 0;
            int limit = Math.Min(contacts.Count, _dxScratch.Length);
            for (int i = 0; i < contacts.Count && matched < limit; i++)
            {
                TouchpadFingerPoint cur = contacts[i];
                if (interiorOnly && IsInExtremeBezelZone(cur))
                {
                    continue;
                }

                for (int j = 0; j < _prevContactCount; j++)
                {
                    TouchpadFingerPoint prev = _prevContacts[j];
                    if (prev.ContactId != cur.ContactId)
                    {
                        continue;
                    }

                    if (interiorOnly && IsInExtremeBezelZone(prev))
                    {
                        break;
                    }

                    _dxScratch[matched] = cur.MmX - prev.MmX;
                    _dyScratch[matched] = cur.MmY - prev.MmY;
                    matched++;
                    break;
                }
            }

            return matched;
        }

        private static double Median3(double a, double b, double c)
        {
            if ((a <= b && b <= c) || (c <= b && b <= a)) return b;
            if ((b <= a && a <= c) || (c <= a && a <= b)) return a;
            return c;
        }

        private static double Min3(double a, double b, double c)
        {
            return Math.Min(a, Math.Min(b, c));
        }

        private static double Max3(double a, double b, double c)
        {
            return Math.Max(a, Math.Max(b, c));
        }

        private void SelectClosestToVelocity(int count, out double bestDx, out double bestDy)
        {
            bestDx = _dxScratch[0];
            bestDy = _dyScratch[0];
            double bestErrSq = ((bestDx - _emaDxMm) * (bestDx - _emaDxMm)) +
                               ((bestDy - _emaDyMm) * (bestDy - _emaDyMm));

            for (int i = 1; i < count; i++)
            {
                double cx = _dxScratch[i];
                double cy = _dyScratch[i];
                double errSq = ((cx - _emaDxMm) * (cx - _emaDxMm)) +
                               ((cy - _emaDyMm) * (cy - _emaDyMm));
                if (errSq < bestErrSq)
                {
                    bestErrSq = errSq;
                    bestDx = cx;
                    bestDy = cy;
                }
            }
        }

        private void CapturePrevContacts(List<TouchpadFingerPoint> contacts)
        {
            if (contacts == null)
            {
                _prevContactCount = 0;
                return;
            }

            int n = Math.Min(contacts.Count, _prevContacts.Length);
            for (int i = 0; i < n; i++)
            {
                _prevContacts[i] = contacts[i];
            }
            _prevContactCount = n;
        }

        private void UpdateRepresentativeNorm(List<TouchpadFingerPoint> contacts)
        {
            if (contacts == null || contacts.Count == 0)
            {
                return;
            }

            if (contacts.Count >= 3)
            {
                TouchpadFingerPoint c = SelectCenterFinger(contacts);
                _lastNormX = c.NormX;
                _lastNormY = c.NormY;
            }
            else
            {
                TouchpadFingerPoint c = SelectSafestInteriorContact(contacts);
                _lastNormX = c.NormX;
                _lastNormY = c.NormY;
            }
        }

        private void InitSessionMonitor(long now)
        {
            _sessionStartTickMs = now;
            _sessionFrames = 0;
            _sessionSentPackets = 0;
            _sessionBursts = 0;
            _sessionOutliersRejected = 0;
            _sessionFingerTransitions = 0;
            _sessionOsTakeovers = 0;
            _sessionTotalMmX = 0.0;
            _sessionTotalMmY = 0.0;
            _sessionMaxFrameMm = 0.0;
            _sessionMaxStepPx = 0.0;
            _sessionMaxGain = 1.0;
        }

        private void RecordFrameMm(double dxMm, double dyMm)
        {
            _sessionTotalMmX += dxMm;
            _sessionTotalMmY += dyMm;
            double stepMm = Math.Sqrt((dxMm * dxMm) + (dyMm * dyMm));
            if (stepMm > _sessionMaxFrameMm)
            {
                _sessionMaxFrameMm = stepMm;
            }
        }

        private void QueueMillimeterDelta(double dxMm, double dyMm, double scale)
        {
            // Smooth monotonic low-speed responsiveness boost:
            // 22.5 mickeys/mm at fine micro-moves (< 0.1mm) tapering smoothly to 14.5 mickeys/mm at >= 1.8mm/frame,
            // overcoming MouseSensitivity=8 low-speed deadzone while keeping fast swipes calm on SmoothMouseXCurve.
            double stepMm = Math.Sqrt((dxMm * dxMm) + (dyMm * dyMm));
            double taper = Math.Min(1.0, stepMm / SlowBoostTaperRangeMm);
            double effectiveMickeysPerMm = BaseMickeysPerMm + (SlowBoostExtraMickeysPerMm * (1.0 - taper));

            double rawMickeyX = (dxMm * effectiveMickeysPerMm * scale) + _mickeyCarryX;
            double rawMickeyY = (dyMm * effectiveMickeysPerMm * scale) + _mickeyCarryY;

            int sendX = (int)Math.Round(rawMickeyX);
            int sendY = (int)Math.Round(rawMickeyY);

            _mickeyCarryX = rawMickeyX - sendX;
            _mickeyCarryY = rawMickeyY - sendY;

            _batchMickeyX += sendX;
            _batchMickeyY += sendY;
            _batchQueuedFrames++;
        }

        private void ResetSingleFingerTracker()
        {
            _singleFingerContactId = -1;
            _osDrivesSingleFinger = false;
        }

        private static bool IsInExtremeBezelZone(TouchpadFingerPoint pt)
        {
            return pt.NormY <= BezelPeelMinNormY ||
                   pt.NormY >= BezelPeelMaxNormY ||
                   pt.NormX <= BezelPeelMinNormX ||
                   pt.NormX >= BezelPeelMaxNormX;
        }

        private static bool AnyContactInBezelZone(List<TouchpadFingerPoint> contacts)
        {
            for (int i = 0; i < contacts.Count; i++)
            {
                if (IsInExtremeBezelZone(contacts[i]))
                {
                    return true;
                }
            }
            return false;
        }

        private static TouchpadFingerPoint SelectSafestInteriorContact(List<TouchpadFingerPoint> contacts)
        {
            TouchpadFingerPoint best = contacts[0];
            double bestMargin = Math.Min(Math.Min(best.NormX, 1.0 - best.NormX), Math.Min(best.NormY, 1.0 - best.NormY));
            for (int i = 1; i < contacts.Count; i++)
            {
                TouchpadFingerPoint c = contacts[i];
                double m = Math.Min(Math.Min(c.NormX, 1.0 - c.NormX), Math.Min(c.NormY, 1.0 - c.NormY));
                if (m > bestMargin)
                {
                    bestMargin = m;
                    best = c;
                }
            }
            return best;
        }

        private void LatchCancelProbe(TouchpadFingerPoint pt)
        {
            _cancelProbeContactId = pt.ContactId;
            _cancelProbeStartMmX = pt.MmX;
            _cancelProbeStartMmY = pt.MmY;
        }

        private bool HasCancelProbeMoved(List<TouchpadFingerPoint> contacts, double thresholdMm)
        {
            if (contacts == null || contacts.Count == 0)
            {
                return false;
            }

            if (!TryFindContactById(contacts, _cancelProbeContactId, out TouchpadFingerPoint pt))
            {
                LatchCancelProbe(contacts[0]);
                return false;
            }

            double dx = pt.MmX - _cancelProbeStartMmX;
            double dy = pt.MmY - _cancelProbeStartMmY;
            return (dx * dx) + (dy * dy) >= (thresholdMm * thresholdMm);
        }

        private static TouchpadFingerPoint SelectCenterFinger(List<TouchpadFingerPoint> contacts)
        {
            TouchpadFingerPoint a = contacts[0];
            TouchpadFingerPoint b = contacts[1];
            TouchpadFingerPoint c = contacts[2];

            if ((a.RawX <= b.RawX && b.RawX <= c.RawX) || (c.RawX <= b.RawX && b.RawX <= a.RawX))
            {
                return b;
            }
            if ((b.RawX <= a.RawX && a.RawX <= c.RawX) || (c.RawX <= a.RawX && a.RawX <= b.RawX))
            {
                return a;
            }
            return c;
        }

        private static bool TryFindContactById(List<TouchpadFingerPoint> contacts, int id, out TouchpadFingerPoint found)
        {
            for (int i = 0; i < contacts.Count; i++)
            {
                if (contacts[i].ContactId == id)
                {
                    found = contacts[i];
                    return true;
                }
            }
            found = default;
            return false;
        }

        private void ResetToIdle(bool releaseLeftIfDown, string endReason)
        {
            long now = NowMs();
            bool shouldSendUp = releaseLeftIfDown && _leftDownInjected;
            if (shouldSendUp && _phase == DragPhase.ActiveDrag)
            {
                FlushPendingMoveInternal(now, forceBeforeRelease: true);
            }

            if (shouldSendUp && !string.IsNullOrEmpty(endReason))
            {
                TouchpadNative.GetCursorPos(out TouchpadNative.POINT endPt);
                int netPxX = endPt.X - _sessionStartCursorPt.X;
                int netPxY = endPt.Y - _sessionStartCursorPt.Y;
                long durMs = Math.Max(0, now - _sessionStartTickMs);

                Program.LogInfoAsync(string.Format(
                    "[Touchpad-Monitor] dur={0}ms frames={1} pkts={2} mm=({3:F1},{4:F1}) netPx=({5},{6}) maxMm={7:F2} maxStepPx={8:F1} maxGain={9:F2}x bursts={10} outliers={11} fingerChg={12} osTakeover={13} end={14}",
                    durMs,
                    _sessionFrames,
                    _sessionSentPackets,
                    _sessionTotalMmX,
                    _sessionTotalMmY,
                    netPxX,
                    netPxY,
                    _sessionMaxFrameMm,
                    _sessionMaxStepPx,
                    _sessionMaxGain,
                    _sessionBursts,
                    _sessionOutliersRejected,
                    _sessionFingerTransitions,
                    _sessionOsTakeovers,
                    endReason));
            }

            _phase = DragPhase.Idle;
            _leftDownInjected = false;
            _isTextSelectionSession = false;
            _lastFingerCountInDrag = 0;
            _prevContactCount = 0;
            _emaDxMm = 0.0;
            _emaDyMm = 0.0;
            _prevStepSpeedMm = 0.0;
            ResetSingleFingerTracker();
            _hasLastPostInjectCursorPt = false;
            _hasRelayFreezeCursorPt = false;
            _cancelProbeContactId = -1;
            _relayTouchStartTickMs = 0;
            _relayMaxFingersSeen = 0;
            _pendingMmX = 0.0;
            _pendingMmY = 0.0;
            _mickeyCarryX = 0.0;
            _mickeyCarryY = 0.0;
            _batchMickeyX = 0;
            _batchMickeyY = 0;
            _batchQueuedFrames = 0;

            TouchpadThreeFingerDragService.SetAwaitingRelayState(false);
            if (shouldSendUp)
            {
                TouchpadThreeFingerDragService.EnsureLeftUpSent();
            }
        }

        private static long NowMs()
        {
            return (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
        }
    }
}
