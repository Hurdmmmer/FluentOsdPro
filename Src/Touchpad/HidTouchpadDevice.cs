// MIT License - FluentOsdPro Touchpad Subsystem
// Preparsed HID descriptor cache, physical millimeter normalization, TipSwitch + Confidence palm rejection,
// and ScanTime multi-packet frame assembler for Windows Precision Touchpads.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FluentOsdPro.Touchpad
{
    internal struct TouchpadFingerPoint
    {
        public int ContactId;
        public int RawX;
        public int RawY;
        public double MmX;
        public double MmY;
        public double NormX;
        public double NormY;
    }

    internal sealed class HidTouchpadDevice : IDisposable
    {
        private sealed class ContactSlotLink
        {
            public ushort LinkCollection;
            public int LogicalMinX;
            public int LogicalMaxX;
            public int LogicalMinY;
            public int LogicalMaxY;
            public double UnitsPerMmX;
            public double UnitsPerMmY;
            public bool HasTipSwitchCap;
            public bool HasConfidenceCap;
        }

        private const double FallbackWidthMm = 110.0;
        private const double FallbackHeightMm = 70.0;

        private IntPtr _preparsedData;
        private readonly ContactSlotLink[] _slots;
        private readonly bool _hasScanTimeCap;
        private readonly bool _hasContactCountCap;
        private readonly ushort[] _usageScratch = new ushort[16];
        private readonly List<TouchpadFingerPoint> _assembledFrame = new List<TouchpadFingerPoint>(8);

        private int _frameExpectedReports;
        private int _frameReceivedSlots;
        private uint _currentFrameScanTime;
        private long _splitFrameStartTickMs;
        private bool _inSplitFrame;
        private bool _disposed;

        public bool IsValid { get; }
        public double PhysicalWidthMm { get; }
        public double PhysicalHeightMm { get; }

        private HidTouchpadDevice(
            IntPtr preparsedData,
            ContactSlotLink[] slots,
            bool hasScanTimeCap,
            bool hasContactCountCap,
            double widthMm,
            double heightMm)
        {
            _preparsedData = preparsedData;
            _slots = slots ?? new ContactSlotLink[0];
            _hasScanTimeCap = hasScanTimeCap;
            _hasContactCountCap = hasContactCountCap;
            PhysicalWidthMm = widthMm;
            PhysicalHeightMm = heightMm;
            IsValid = _preparsedData != IntPtr.Zero && _slots.Length > 0;
        }

        public static HidTouchpadDevice Create(IntPtr deviceHandle)
        {
            if (deviceHandle == IntPtr.Zero)
            {
                return new HidTouchpadDevice(IntPtr.Zero, null, false, false, 0, 0);
            }

            uint preparsedSize = 0;
            TouchpadNative.GetRawInputDeviceInfoW(deviceHandle, TouchpadNative.RIDI_PREPARSEDDATA, IntPtr.Zero, ref preparsedSize);
            if (preparsedSize == 0 || preparsedSize > 65536)
            {
                return new HidTouchpadDevice(IntPtr.Zero, null, false, false, 0, 0);
            }

            IntPtr preparsed = Marshal.AllocHGlobal((int)preparsedSize);
            if (TouchpadNative.GetRawInputDeviceInfoW(deviceHandle, TouchpadNative.RIDI_PREPARSEDDATA, preparsed, ref preparsedSize) == unchecked((uint)-1))
            {
                Marshal.FreeHGlobal(preparsed);
                return new HidTouchpadDevice(IntPtr.Zero, null, false, false, 0, 0);
            }

            if (TouchpadNative.HidP_GetCaps(preparsed, out TouchpadNative.HIDP_CAPS caps) != TouchpadNative.HIDP_STATUS_SUCCESS ||
                caps.UsagePage != TouchpadNative.HidUsagePageDigitizer ||
                caps.Usage != TouchpadNative.HidUsageTouchpad ||
                caps.NumberInputValueCaps == 0)
            {
                Marshal.FreeHGlobal(preparsed);
                return new HidTouchpadDevice(IntPtr.Zero, null, false, false, 0, 0);
            }

            ushort valLen = caps.NumberInputValueCaps;
            TouchpadNative.HIDP_VALUE_CAPS[] valCaps = new TouchpadNative.HIDP_VALUE_CAPS[valLen];
            if (TouchpadNative.HidP_GetValueCaps(TouchpadNative.HIDP_REPORT_TYPE.HidP_Input, valCaps, ref valLen, preparsed) != TouchpadNative.HIDP_STATUS_SUCCESS)
            {
                Marshal.FreeHGlobal(preparsed);
                return new HidTouchpadDevice(IntPtr.Zero, null, false, false, 0, 0);
            }

            TouchpadNative.HIDP_BUTTON_CAPS[] btnCaps = new TouchpadNative.HIDP_BUTTON_CAPS[0];
            ushort btnLen = caps.NumberInputButtonCaps;
            if (btnLen > 0)
            {
                btnCaps = new TouchpadNative.HIDP_BUTTON_CAPS[btnLen];
                if (TouchpadNative.HidP_GetButtonCaps(TouchpadNative.HIDP_REPORT_TYPE.HidP_Input, btnCaps, ref btnLen, preparsed) != TouchpadNative.HIDP_STATUS_SUCCESS)
                {
                    btnLen = 0;
                }
            }

            bool hasScanTime = false;
            bool hasContactCount = false;
            List<ushort> linkIds = new List<ushort>(6);

            for (int i = 0; i < valLen; i++)
            {
                TouchpadNative.HIDP_VALUE_CAPS vc = valCaps[i];
                if (vc.LinkCollection == 0)
                {
                    if (HasValueUsage(ref vc, TouchpadNative.HidUsagePageDigitizer, TouchpadNative.HidUsageScanTime))
                    {
                        hasScanTime = true;
                    }
                    if (HasValueUsage(ref vc, TouchpadNative.HidUsagePageDigitizer, TouchpadNative.HidUsageContactCount))
                    {
                        hasContactCount = true;
                    }
                }
                else if (HasValueUsage(ref vc, TouchpadNative.HidUsagePageGenericDesktop, TouchpadNative.HidUsageX) ||
                         HasValueUsage(ref vc, TouchpadNative.HidUsagePageGenericDesktop, TouchpadNative.HidUsageY))
                {
                    if (!linkIds.Contains(vc.LinkCollection))
                    {
                        linkIds.Add(vc.LinkCollection);
                    }
                }
            }

            linkIds.Sort();
            List<ContactSlotLink> slots = new List<ContactSlotLink>(linkIds.Count);
            double detectedWidthMm = FallbackWidthMm;
            double detectedHeightMm = FallbackHeightMm;

            for (int idx = 0; idx < linkIds.Count; idx++)
            {
                ushort link = linkIds[idx];
                TouchpadNative.HIDP_VALUE_CAPS? xCap = null;
                TouchpadNative.HIDP_VALUE_CAPS? yCap = null;

                for (int i = 0; i < valLen; i++)
                {
                    TouchpadNative.HIDP_VALUE_CAPS vc = valCaps[i];
                    if (vc.LinkCollection != link) continue;
                    if (HasValueUsage(ref vc, TouchpadNative.HidUsagePageGenericDesktop, TouchpadNative.HidUsageX)) xCap = vc;
                    if (HasValueUsage(ref vc, TouchpadNative.HidUsagePageGenericDesktop, TouchpadNative.HidUsageY)) yCap = vc;
                }

                if (!xCap.HasValue || !yCap.HasValue)
                {
                    continue;
                }

                bool hasTip = false;
                bool hasConf = false;
                for (int b = 0; b < btnLen; b++)
                {
                    TouchpadNative.HIDP_BUTTON_CAPS bc = btnCaps[b];
                    if (bc.LinkCollection != link) continue;
                    if (HasButtonUsage(ref bc, TouchpadNative.HidUsagePageDigitizer, TouchpadNative.HidUsageTipSwitch)) hasTip = true;
                    if (HasButtonUsage(ref bc, TouchpadNative.HidUsagePageDigitizer, TouchpadNative.HidUsageConfidence)) hasConf = true;
                }

                TouchpadNative.HIDP_VALUE_CAPS xc = xCap.Value;
                TouchpadNative.HIDP_VALUE_CAPS yc = yCap.Value;

                double widthMm = ComputeAxisPhysicalMillimeters(xc.PhysicalMin, xc.PhysicalMax, xc.Units, xc.UnitsExp, FallbackWidthMm, 45.0, 220.0);
                double heightMm = ComputeAxisPhysicalMillimeters(yc.PhysicalMin, yc.PhysicalMax, yc.Units, yc.UnitsExp, FallbackHeightMm, 30.0, 160.0);
                detectedWidthMm = widthMm;
                detectedHeightMm = heightMm;

                int spanX = Math.Max(1, xc.LogicalMax - xc.LogicalMin);
                int spanY = Math.Max(1, yc.LogicalMax - yc.LogicalMin);

                slots.Add(new ContactSlotLink
                {
                    LinkCollection = link,
                    LogicalMinX = xc.LogicalMin,
                    LogicalMaxX = xc.LogicalMax,
                    LogicalMinY = yc.LogicalMin,
                    LogicalMaxY = yc.LogicalMax,
                    UnitsPerMmX = spanX / widthMm,
                    UnitsPerMmY = spanY / heightMm,
                    HasTipSwitchCap = hasTip,
                    HasConfidenceCap = hasConf
                });
            }

            if (slots.Count == 0)
            {
                Marshal.FreeHGlobal(preparsed);
                return new HidTouchpadDevice(IntPtr.Zero, null, false, false, 0, 0);
            }

            Program.LogInfo(string.Format(
                "[Touchpad] Bound Precision Touchpad HID (Slots={0}, Physical={1:F1}x{2:F1}mm, UnitsPerMm={3:F1}x{4:F1}, Confidence={5})",
                slots.Count,
                detectedWidthMm,
                detectedHeightMm,
                slots[0].UnitsPerMmX,
                slots[0].UnitsPerMmY,
                slots[0].HasConfidenceCap));

            return new HidTouchpadDevice(
                preparsed,
                slots.ToArray(),
                hasScanTime,
                hasContactCount,
                detectedWidthMm,
                detectedHeightMm);
        }

        /// <summary>
        /// Parses a single HID report and returns true once a full hardware scan frame is assembled
        /// (handling both all-in-one reports and hybrid batched continuation reports).
        /// </summary>
        public bool TryParseReport(IntPtr reportPtr, uint reportLen, out List<TouchpadFingerPoint> completedContacts)
        {
            completedContacts = null;
            if (!IsValid || reportPtr == IntPtr.Zero || reportLen == 0)
            {
                return false;
            }

            uint scanTime = 0;
            if (_hasScanTimeCap)
            {
                TouchpadNative.HidP_GetUsageValue(
                    TouchpadNative.HIDP_REPORT_TYPE.HidP_Input,
                    TouchpadNative.HidUsagePageDigitizer,
                    0,
                    TouchpadNative.HidUsageScanTime,
                    out scanTime,
                    _preparsedData,
                    reportPtr,
                    reportLen);
            }

            uint rawContactCount = 0;
            bool gotCount = false;
            if (_hasContactCountCap &&
                TouchpadNative.HidP_GetUsageValue(
                    TouchpadNative.HIDP_REPORT_TYPE.HidP_Input,
                    TouchpadNative.HidUsagePageDigitizer,
                    0,
                    TouchpadNative.HidUsageContactCount,
                    out rawContactCount,
                    _preparsedData,
                    reportPtr,
                    reportLen) == TouchpadNative.HIDP_STATUS_SUCCESS)
            {
                gotCount = true;
            }

            // Windows Precision Touchpad Hybrid / Serial (Slots=1) frame assembly:
            // When Slots=1 and 3 fingers touch the pad, hardware sends 3 sequential reports:
            //   Report 1: ContactCount = 3, ScanTime = T, Finger #1
            //   Report 2: ContactCount = 0, ScanTime = T (or T+1 if 100us timer ticks mid-burst), Finger #2
            //   Report 3: ContactCount = 0, ScanTime = T (or T+1), Finger #3
            long nowMs = (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
            bool isStandaloneZeroCount = false;

            if (gotCount && rawContactCount > 0)
            {
                bool sameIncompleteScanFrame =
                    _inSplitFrame &&
                    _hasScanTimeCap &&
                    scanTime == _currentFrameScanTime &&
                    _frameReceivedSlots < _frameExpectedReports;

                if (!sameIncompleteScanFrame)
                {
                    _assembledFrame.Clear();
                    _frameExpectedReports = (int)rawContactCount;
                    _frameReceivedSlots = 0;
                    _currentFrameScanTime = scanTime;
                    _splitFrameStartTickMs = nowMs;
                    _inSplitFrame = _frameExpectedReports > _slots.Length;
                }
            }
            else if (_inSplitFrame &&
                     _frameReceivedSlots < _frameExpectedReports &&
                     (nowMs - _splitFrameStartTickMs) <= 25)
            {
                // Continuation packet (ContactCount == 0) belonging to the active split frame;
                // tolerate +1/+2 ScanTime tick jitter across serial I2C reports so we never split 3 fingers into fake 1-finger frames.
            }
            else
            {
                // Standalone zero-contact lift report (all fingers left touchpad) or orphaned continuation packet
                isStandaloneZeroCount = gotCount && rawContactCount == 0;
                _assembledFrame.Clear();
                _frameExpectedReports = _slots.Length;
                _frameReceivedSlots = 0;
                _currentFrameScanTime = scanTime;
                _inSplitFrame = false;
            }

            for (int i = 0; i < _slots.Length; i++)
            {
                if (_frameExpectedReports > 0 && _frameReceivedSlots >= _frameExpectedReports)
                {
                    break;
                }
                _frameReceivedSlots++;

                ContactSlotLink slot = _slots[i];

                if (slot.HasTipSwitchCap)
                {
                    uint usageCount = (uint)_usageScratch.Length;
                    int status = TouchpadNative.HidP_GetUsages(
                        TouchpadNative.HIDP_REPORT_TYPE.HidP_Input,
                        TouchpadNative.HidUsagePageDigitizer,
                        slot.LinkCollection,
                        _usageScratch,
                        ref usageCount,
                        _preparsedData,
                        reportPtr,
                        reportLen);

                    if (status != TouchpadNative.HIDP_STATUS_SUCCESS)
                    {
                        continue;
                    }

                    bool tipOn = false;
                    bool confOn = !slot.HasConfidenceCap;
                    for (int u = 0; u < usageCount; u++)
                    {
                        ushort usage = _usageScratch[u];
                        if (usage == TouchpadNative.HidUsageTipSwitch) tipOn = true;
                        else if (usage == TouchpadNative.HidUsageConfidence) confOn = true;
                    }

                    // Reject lifted finger (TipSwitch=0) or hardware-flagged palm touch (Confidence=0)
                    if (!tipOn || !confOn)
                    {
                        continue;
                    }
                }

                if (TouchpadNative.HidP_GetUsageValue(
                        TouchpadNative.HIDP_REPORT_TYPE.HidP_Input,
                        TouchpadNative.HidUsagePageGenericDesktop,
                        slot.LinkCollection,
                        TouchpadNative.HidUsageX,
                        out uint ux,
                        _preparsedData,
                        reportPtr,
                        reportLen) != TouchpadNative.HIDP_STATUS_SUCCESS ||
                    TouchpadNative.HidP_GetUsageValue(
                        TouchpadNative.HIDP_REPORT_TYPE.HidP_Input,
                        TouchpadNative.HidUsagePageGenericDesktop,
                        slot.LinkCollection,
                        TouchpadNative.HidUsageY,
                        out uint uy,
                        _preparsedData,
                        reportPtr,
                        reportLen) != TouchpadNative.HIDP_STATUS_SUCCESS)
                {
                    continue;
                }

                int rx = unchecked((int)ux);
                int ry = unchecked((int)uy);
                if (rx == 0 && ry == 0 && slot.LogicalMinX == 0 && slot.LogicalMinY == 0 && !slot.HasTipSwitchCap)
                {
                    continue;
                }

                // Unwrap 16-bit two's complement negative border values (e.g. 0xFFFA = -6 when touching top/left bezel)
                // and strictly clamp to [LogicalMin, LogicalMax] so edge touches NEVER wrap into huge positive jumps!
                if (slot.LogicalMinX >= 0 && slot.LogicalMaxX < 32768 && rx >= 32768 && rx <= 65535)
                {
                    rx -= 65536;
                }
                if (slot.LogicalMinY >= 0 && slot.LogicalMaxY < 32768 && ry >= 32768 && ry <= 65535)
                {
                    ry -= 65536;
                }
                int clampedRx = Math.Max(slot.LogicalMinX, Math.Min(slot.LogicalMaxX, rx));
                int clampedRy = Math.Max(slot.LogicalMinY, Math.Min(slot.LogicalMaxY, ry));

                uint rawId = (uint)i;
                if (TouchpadNative.HidP_GetUsageValue(
                        TouchpadNative.HIDP_REPORT_TYPE.HidP_Input,
                        TouchpadNative.HidUsagePageDigitizer,
                        slot.LinkCollection,
                        TouchpadNative.HidUsageContactId,
                        out uint parsedId,
                        _preparsedData,
                        reportPtr,
                        reportLen) == TouchpadNative.HIDP_STATUS_SUCCESS)
                {
                    rawId = parsedId;
                }

                int cid = unchecked((int)rawId);
                bool duplicate = false;
                for (int k = 0; k < _assembledFrame.Count; k++)
                {
                    if (_assembledFrame[k].ContactId == cid)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (duplicate)
                {
                    continue;
                }

                int spanX = Math.Max(1, slot.LogicalMaxX - slot.LogicalMinX);
                int spanY = Math.Max(1, slot.LogicalMaxY - slot.LogicalMinY);
                double normX = Math.Max(0.0, Math.Min(1.0, (double)(clampedRx - slot.LogicalMinX) / spanX));
                double normY = Math.Max(0.0, Math.Min(1.0, (double)(clampedRy - slot.LogicalMinY) / spanY));

                _assembledFrame.Add(new TouchpadFingerPoint
                {
                    ContactId = cid,
                    RawX = clampedRx,
                    RawY = clampedRy,
                    MmX = (clampedRx - slot.LogicalMinX) / slot.UnitsPerMmX,
                    MmY = (clampedRy - slot.LogicalMinY) / slot.UnitsPerMmY,
                    NormX = normX,
                    NormY = normY
                });
            }

            if (_inSplitFrame && _frameReceivedSlots < _frameExpectedReports)
            {
                // Still waiting for remaining serial finger packets of this ScanTime frame
                return false;
            }

            _inSplitFrame = false;

            // In Windows PTP protocol, a valid standalone active-finger report ALWAYS has ContactCount >= 1.
            // A report with ContactCount == 0 and TipSwitch == 1 outside a split frame is an orphaned continuation
            // packet whose header packet was dropped; discard it so it never causes a 3 -> 1 -> 3 finger-count glitch.
            if (isStandaloneZeroCount && _assembledFrame.Count > 0)
            {
                _assembledFrame.Clear();
                return false;
            }

            completedContacts = _assembledFrame;
            return true;
        }

        private static double ComputeAxisPhysicalMillimeters(
            int physMin,
            int physMax,
            uint units,
            uint unitsExp,
            double fallbackMm,
            double minReasonableMm,
            double maxReasonableMm)
        {
            int rawSpan = physMax - physMin;
            if (rawSpan <= 0)
            {
                return fallbackMm;
            }

            // USB HID Unit System lower nibble:
            // 0x1 = SI Linear (centimeters -> * 10.0 mm)
            // 0x3 = English Linear (inches -> * 25.4 mm)
            uint unitSystem = units & 0x0F;
            double baseUnitToMm;
            if (unitSystem == 0x01)
            {
                baseUnitToMm = 10.0;
            }
            else if (unitSystem == 0x03)
            {
                baseUnitToMm = 25.4;
            }
            else
            {
                return fallbackMm;
            }

            int exp = (int)(unitsExp & 0x0F);
            if (exp >= 8)
            {
                exp -= 16;
            }

            double mm = rawSpan * baseUnitToMm * Math.Pow(10.0, exp);
            if (double.IsNaN(mm) || double.IsInfinity(mm) || mm < minReasonableMm || mm > maxReasonableMm)
            {
                return fallbackMm;
            }

            return mm;
        }

        private static bool HasValueUsage(ref TouchpadNative.HIDP_VALUE_CAPS vc, ushort page, ushort usage)
        {
            if (vc.UsagePage != page) return false;
            return vc.IsRange != 0
                ? (usage >= vc.UsageMin && usage <= vc.UsageMax)
                : (vc.NotRangeUsage == usage);
        }

        private static bool HasButtonUsage(ref TouchpadNative.HIDP_BUTTON_CAPS bc, ushort page, ushort usage)
        {
            if (bc.UsagePage != page) return false;
            return bc.IsRange != 0
                ? (usage >= bc.UsageMin && usage <= bc.UsageMax)
                : (bc.NotRangeUsage == usage);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_preparsedData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_preparsedData);
                _preparsedData = IntPtr.Zero;
            }
        }
    }
}
