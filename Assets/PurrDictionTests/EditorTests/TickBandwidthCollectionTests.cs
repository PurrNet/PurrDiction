using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PurrNet.Packing;
using PurrNet.Prediction.Profiler;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PurrNet.Prediction.Tests.Editor
{
    public sealed class TickBandwidthCollectionTests
    {
        static readonly FieldInfo Subscribers = typeof(TickBandwidthProfiler).GetField("_onTickEnded",
            BindingFlags.Static | BindingFlags.NonPublic);
        Action _previousSubscribers;
        bool _previousPolling;

        [SetUp]
        public void IsolateConsumers()
        {
            _previousSubscribers = (Action)Subscribers.GetValue(null);
            _previousPolling = TickBandwidthProfiler.collectWithoutSubscribers;
            Subscribers.SetValue(null, null);
            TickBandwidthProfiler.collectWithoutSubscribers = false;
            TickBandwidthProfiler.MarkEndOfTick();
        }

        [TearDown]
        public void RestoreConsumers()
        {
            Subscribers.SetValue(null, null);
            TickBandwidthProfiler.MarkEndOfTick();
            Subscribers.SetValue(null, _previousSubscribers);
            // Setting polling refreshes the collection flag for the restored subscribers.
            TickBandwidthProfiler.collectWithoutSubscribers = _previousPolling;
        }

        [Test]
        public void UnobservedTicksDoNotRecordStateOrInputSamples()
        {
            RecordAll();
            Assert.That(TickBandwidthProfiler.wroteStates, Is.Empty);
            Assert.That(TickBandwidthProfiler.readStates, Is.Empty);
            Assert.That(TickBandwidthProfiler.wroteInputs, Is.Empty);
            Assert.That(TickBandwidthProfiler.readInputs, Is.Empty);
        }

        [Test]
        public void TickSubscribersReceiveAllSamplesAndUnsubscribingStopsCapture()
        {
            IReadOnlyList<PackingInfo> observed = null;
            int ticks = 0;
            Action consumer = () =>
            {
                ticks++;
                observed = TickBandwidthProfiler.wroteStates;
                Assert.That(observed.Count, Is.EqualTo(1));
                Assert.That(observed[0].parent, Is.EqualTo(typeof(TickBandwidthCollectionTests)));
                Assert.That(observed[0].bitCount, Is.EqualTo(11));
                Assert.That(TickBandwidthProfiler.readStates[0].bitCount, Is.EqualTo(12));
                Assert.That(TickBandwidthProfiler.wroteInputs[0].bitCount, Is.EqualTo(13));
                Assert.That(TickBandwidthProfiler.readInputs[0].bitCount, Is.EqualTo(14));
            };
            TickBandwidthProfiler.onTickEnded += consumer;
            RecordAll();
            TickBandwidthProfiler.MarkEndOfTick();
            Assert.That(ticks, Is.EqualTo(1));
            Assert.That(observed, Is.Empty, "samples are only live during the tick-ended callback");
            Assert.That(TickBandwidthProfiler.collectWithoutSubscribers, Is.False,
                "reading inside the profiler callback must not permanently enable collection");

            TickBandwidthProfiler.onTickEnded -= consumer;
            RecordAll();
            Assert.That(observed, Is.Empty);
        }

        [Test]
        public void DirectPollingStartsCaptureAndCanBeStopped()
        {
            var observed = TickBandwidthProfiler.wroteStates;
            Assert.That(TickBandwidthProfiler.collectWithoutSubscribers, Is.True);
            TickBandwidthProfiler.OnWroteState(typeof(int), 17, null);
            Assert.That(observed.Count, Is.EqualTo(1));
            Assert.That(observed[0].bitCount, Is.EqualTo(17));
            TickBandwidthProfiler.collectWithoutSubscribers = false;
            TickBandwidthProfiler.OnWroteState(typeof(int), 19, null);
            Assert.That(observed.Count, Is.EqualTo(1));
            TickBandwidthProfiler.MarkEndOfTick();
            Assert.That(observed, Is.Empty);
        }

        [Test]
        public void AFailingConsumerStillClearsTheFinishedTick()
        {
            IReadOnlyList<PackingInfo> observed = null;
            TickBandwidthProfiler.onTickEnded += () =>
            {
                observed = TickBandwidthProfiler.wroteStates;
                throw new InvalidOperationException("profiler consumer failed");
            };
            RecordAll();
            Assert.Throws<InvalidOperationException>(TickBandwidthProfiler.MarkEndOfTick);
            Assert.That(observed, Is.Empty);
            Assert.That(TickBandwidthProfiler.collectWithoutSubscribers, Is.False);
        }

        static void RecordAll()
        {
            var type = typeof(TickBandwidthCollectionTests);
            TickBandwidthProfiler.OnWroteState(type, 11, null);
            TickBandwidthProfiler.OnReadState(type, 12, null);
            TickBandwidthProfiler.OnWroteInput(type, 13, null);
            TickBandwidthProfiler.OnReadInput(type, 14, null);
        }
    }

    public sealed class BandwidthOptimizationTests
    {
        [OneTimeSetUp]
        public void RegisterPackers() => NetworkManager.CallAllRegisters();

        [Test]
        public void QuantizedDeltaCodecRoundTripsAcrossAllBucketsAndEdgeValues()
        {
            int[] values = { 0, 1, -1, 31, -32, 32, -33, 255, -256, 256, -257, 4095, -4096, 4096, -4097, 100000, -100000, int.MinValue, int.MaxValue };
            using var packer = BitPackerPool.Get();
            foreach (int oldVal in new[] { 0, 1000, -500 })
            {
                foreach (int delta in values)
                {
                    int newVal = unchecked(oldVal + delta);
                    packer.ResetPositionAndMode(false);
                    bool changed = QuantizedDeltaCodec.WriteIntDelta(oldVal, newVal, packer);
                    Assert.That(changed, Is.EqualTo(oldVal != newVal));
                    int bits = packer.positionInBits;
                    if (delta == 0) Assert.That(bits, Is.EqualTo(1));
                    else if (delta >= -32 && delta <= 31) Assert.That(bits, Is.EqualTo(9));
                    else if (delta >= -256 && delta <= 255) Assert.That(bits, Is.EqualTo(12));
                    else if (delta >= -4096 && delta <= 4095) Assert.That(bits, Is.EqualTo(16));
                    packer.ResetPositionAndMode(true);
                    int decoded = QuantizedDeltaCodec.ReadIntDelta(oldVal, packer);
                    Assert.That(decoded, Is.EqualTo(newVal), $"old={oldVal}, delta={delta}");
                    Assert.That(packer.positionInBits, Is.EqualTo(bits));
                }
            }
        }

        [Test]
        public void ServerFrameHeaderRoundTripsAndCompressesSteadyDeltaHeaders()
        {
            var cases = new[]
            {
                new PredictionManager.ServerFrameHeader
                {
                    serverTick = 200000, baselineTick = 199999, inputAck = 200002,
                    fullFrame = false, hasInputMargin = true, inputMargin = 2,
                    hasInputSlack = false, inputSlackMs = 0, frameBits = 320,
                    sharedStart = 0, sharedBits = 0
                },
                new PredictionManager.ServerFrameHeader
                {
                    serverTick = 200003, baselineTick = 200000, inputAck = 200001,
                    fullFrame = false, hasInputMargin = true, inputMargin = -1,
                    hasInputSlack = true, inputSlackMs = 14, frameBits = 1200,
                    sharedStart = 96, sharedBits = 800
                },
                new PredictionManager.ServerFrameHeader
                {
                    serverTick = 10, baselineTick = 0, inputAck = 0,
                    fullFrame = true, hasInputMargin = false, inputMargin = 0,
                    hasInputSlack = false, inputSlackMs = 0, frameBits = 2400,
                    sharedStart = 0, sharedBits = 0
                }
            };

            using var packer = BitPackerPool.Get();
            for (int i = 0; i < cases.Length; i++)
            {
                packer.ResetPositionAndMode(false);
                Packer<PredictionManager.ServerFrameHeader>.Write(packer, cases[i]);
                int bits = packer.positionInBits;
                if (i == 0)
                    Assert.That(bits, Is.LessThanOrEqualTo(64), "steady 1-tick delta header without shared must fit in <= 8 bytes");
                packer.ResetPositionAndMode(true);
                var decoded = Packer<PredictionManager.ServerFrameHeader>.Read(packer);
                Assert.That(packer.positionInBits, Is.EqualTo(bits));
                Assert.That(decoded.serverTick, Is.EqualTo(cases[i].serverTick));
                Assert.That(decoded.baselineTick, Is.EqualTo(cases[i].baselineTick));
                Assert.That(decoded.inputAck, Is.EqualTo(cases[i].inputAck));
                Assert.That(decoded.fullFrame, Is.EqualTo(cases[i].fullFrame));
                Assert.That(decoded.hasInputMargin, Is.EqualTo(cases[i].hasInputMargin));
                Assert.That(decoded.inputMargin, Is.EqualTo(cases[i].inputMargin));
                Assert.That(decoded.hasInputSlack, Is.EqualTo(cases[i].hasInputSlack));
                Assert.That(decoded.inputSlackMs, Is.EqualTo(cases[i].inputSlackMs));
                Assert.That(decoded.frameBits, Is.EqualTo(cases[i].frameBits));
                Assert.That(decoded.sharedStart, Is.EqualTo(cases[i].sharedStart));
                Assert.That(decoded.sharedBits, Is.EqualTo(cases[i].sharedBits));
            }
        }

        [Test]
        public void AddressedSectionDeltaIdsShrinkSortedMultiComponentRecords()
        {
            const int objects = 100;
            var ids = new List<PredictedComponentID>(objects * 2);
            for (uint obj = 200; obj < 200 + objects; obj++)
            {
                ids.Add(new PredictedComponentID(new PredictedObjectID(obj), 0));
                ids.Add(new PredictedComponentID(new PredictedObjectID(obj), 1));
            }

            using var section = BitPackerPool.Get();
            using var payload = BitPackerPool.Get();
            payload.WriteBits(0x5u, 3);
            AddressedPredictionRecords.WriteSectionCount(ids.Count, section);
            AddressedPredictionRecords.IdState idState = default;
            int idBitsTotal = 0;
            for (int i = 0; i < ids.Count; i++)
            {
                int before = section.positionInBits;
                AddressedPredictionRecords.WriteRecord(section, ids[i], false, payload, ref idState);
                // Subtract isFull(1) + payloadBits(8) + payload(3) = 12 bits to isolate ID bits.
                idBitsTotal += (section.positionInBits - before) - 12;
            }

            // Old uncompressed IDs: 200 * (16 + 8) = 4800 bits. New delta IDs: 17 + 99*11 + 100*2 = 1306 bits.
            Assert.That(idBitsTotal, Is.LessThan(1400));

            section.ResetPositionAndMode(true);
            var readIds = new List<PredictedComponentID>(ids.Count);
            AddressedPredictionRecords.ReadSectionInPlace((id, isFull, src, len) =>
            {
                Assert.That(isFull, Is.False);
                Assert.That(src.ReadBits((byte)len), Is.EqualTo(0x5UL));
                readIds.Add(id);
            }, section);
            Assert.That(readIds, Is.EqualTo(ids));
        }

        [Test]
        public void PredictedTransformOmitsMicroJitterAndQuaternionSignFlips()
        {
            var go = new GameObject("TransformBandwidthProbe");
            try
            {
                var pt = go.AddComponent<PredictedTransform>();
                var rot = Quaternion.Euler(30f, 45f, 60f);
                var baseline = new PredictedTransformState { unityPosition = new Vector3(1.234f, 5.678f, -9.012f), unityRotation = rot };
                var jitteredFlipped = new PredictedTransformState
                {
                    unityPosition = baseline.unityPosition + new Vector3(0.0002f, -0.0002f, 0.0001f),
                    unityRotation = new Quaternion(-rot.x, -rot.y, -rot.z, -rot.w)
                };

                using var packer = BitPackerPool.Get();
                bool changed = pt.WriteDeltaStateAndCheckChanged(packer, in baseline, in jitteredFlipped);
                Assert.That(changed, Is.False, "sub-quantum jitter and negated quaternion hemisphere must report unchanged");

                // Moving transform under Medium accuracy round-trips within 0.001 precision and stays compact.
                var moved = new PredictedTransformState
                {
                    unityPosition = baseline.unityPosition + new Vector3(0.12f, 0f, -0.08f),
                    unityRotation = rot
                };
                packer.ResetPositionAndMode(false);
                Assert.That(pt.WriteDeltaStateAndCheckChanged(packer, in baseline, in moved), Is.True);
                int movedBits = packer.positionInBits;
                // 1 (posChanged) + 12 (X=120mm) + 1 (Y=0) + 12 (Z=-80mm) + 1 (rot unchanged) = 27 bits (was 38 bits).
                Assert.That(movedBits, Is.LessThanOrEqualTo(28));
                packer.ResetPositionAndMode(true);
                PredictedTransformState decoded = default;
                pt.DecodeDeltaState(packer, in baseline, ref decoded);
                Assert.That(Vector3.Distance(decoded.unityPosition, moved.unityPosition), Is.LessThan(0.002f));
                Assert.That(Quaternion.Angle(decoded.unityRotation, moved.unityRotation), Is.LessThan(0.1f));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void PredictedRigidbodyOmitsSleepingVelocitiesAnd2DStaysBitAccurate()
        {
            var go3d = new GameObject("Rb3DBandwidthProbe");
            var go2d = new GameObject("Rb2DBandwidthProbe");
            try
            {
                var rb3d = go3d.AddComponent<PredictedRigidbody>();
                var rb2d = go2d.AddComponent<PredictedRigidbody2D>();

                using var packer = BitPackerPool.Get();
                var sleeping3d = new UnityRigidbodyState { isSleeping = true, useGravity = true };
                Assert.That(rb3d.WriteDeltaStateAndCheckChanged(packer, in sleeping3d, in sleeping3d), Is.False);
                Assert.That(packer.positionInBits, Is.EqualTo(1));

                var base2d = new UnityRigidbody2DState { linearVelocity = new Vector2(1.1234567f, 2.7654321f), angularVelocity = 0.5432109f, linearDamping = 0.123456f, bodyType = 0, isSleeping = false };
                var moved2d = new UnityRigidbody2DState { linearVelocity = new Vector2(1.1500012f, 1.8500034f), angularVelocity = 0.5432198f, linearDamping = 0.123456f, bodyType = 0, isSleeping = false };
                packer.ResetPositionAndMode(false);
                Assert.That(rb2d.WriteDeltaStateAndCheckChanged(packer, in base2d, in moved2d), Is.True);
                packer.ResetPositionAndMode(true);
                UnityRigidbody2DState decoded2d = default;
                rb2d.DecodeDeltaState(packer, in base2d, ref decoded2d);
                Assert.That(BitConverter.SingleToInt32Bits(decoded2d.linearVelocity.x), Is.EqualTo(BitConverter.SingleToInt32Bits(moved2d.linearVelocity.x)));
                Assert.That(BitConverter.SingleToInt32Bits(decoded2d.linearVelocity.y), Is.EqualTo(BitConverter.SingleToInt32Bits(moved2d.linearVelocity.y)));
                Assert.That(BitConverter.SingleToInt32Bits(decoded2d.angularVelocity), Is.EqualTo(BitConverter.SingleToInt32Bits(moved2d.angularVelocity)));
                Assert.That(BitConverter.SingleToInt32Bits(decoded2d.linearDamping), Is.EqualTo(BitConverter.SingleToInt32Bits(moved2d.linearDamping)));
                Assert.That(decoded2d.bodyType, Is.EqualTo(moved2d.bodyType));
                Assert.That(decoded2d.isSleeping, Is.EqualTo(moved2d.isSleeping));
            }
            finally
            {
                Object.DestroyImmediate(go3d);
                Object.DestroyImmediate(go2d);
            }
        }
    }
}
