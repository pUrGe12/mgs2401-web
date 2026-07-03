//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// Model of the Mindgrove / Shakti SSPI ("Standard SPI") controller used by the MGS2401
// (Shakti C-Class) at 0x20000/0x20100/0x20200/0x20300 (SPI0-3). PLIC sources 62-65.
//
// NOTE ON SOURCES: the Shakti SoC Device Register Manual V1.3 documents an OLDER "SPI" block
// (SPI Control Register 1/2 + five Data registers). The April-2026 silicon uses the *SSPI*
// block below, whose register map is authoritative from the Mindgrove sources:
//   - drivers/spi/spi_shakti.h + spi_shakti.c (Mindgrove zephyr fork, branch s2401-plic-fix
//     @717d82ce5, "shakti,spi") - register offsets, bitfields, FIFO depth, transfer sequence.
//   - nuttx secure_iot_reg.h SPI_Type - cross-check (four SSPIs @ 0x20000..0x20300).
// See docs/15-mgs2401-provenance-and-corrections.md and docs/14-shakti-uart-model.md.
//
// Register map (32-bit registers):
//   0x00 COMMCTRL  (R/W)  MASTER[0] ENABLE[1] LSB_FIRST[2] COMM_MODE[5:4]
//                         TOTAL_BITS_TX[13:6] TOTAL_BITS_RX[21:14] OUT_EN[25:22]
//   0x04 CLKCTRL   (R/W)  polarity/phase/prescale/SS-delays
//   0x08 TXREG     (W)    transmit data (8/16/32-bit, width = TOTAL_BITS_TX)
//   0x0C RXREG     (R)    receive data (8/16/32-bit, width = TOTAL_BITS_RX)
//   0x10 INTR_EN   (R/W)  per-condition interrupt enables (mirror FIFOSTS bit positions)
//   0x14 FIFOSTS   (R)    TX_EMPTY[0] TX_FULL[8] RX_EMPTY[9] RX_FULL[17]
//   0x18 COMMSTS   (R)    BUSY[0] TX_EN[1] RX_NOT_EN[2] TX_FIFO[5:3] RX_FIFO[8:6] OVR[9]
//   0x1C INQUAL    (R/W)  input qualification
//
using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.SPI
{
    // Firmware accesses TX/RX/COMMSTS as 8/16/32-bit; model as double-word and let the bus
    // synthesize narrower accesses into double-word ones.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class Shakti_SPI : NullRegistrationPointPeripheralContainer<ISPIPeripheral>, IDoubleWordPeripheral, IKnownSize
    {
        public Shakti_SPI(IMachine machine) : base(machine)
        {
            txFifo = new Queue<byte>();
            rxFifo = new Queue<byte>();

            var registersMap = new Dictionary<long, DoubleWordRegister>
            {
                {(long)Registers.CommControl, new DoubleWordRegister(this)
                    .WithFlag(0, name: "MASTER")
                    .WithFlag(1, out enable, name: "ENABLE")
                    .WithFlag(2, name: "LSB_FIRST")
                    .WithReservedBits(3, 1)
                    .WithValueField(4, 2, name: "COMM_MODE")
                    .WithValueField(6, 8, out totalBitsTx, name: "TOTAL_BITS_TX")
                    .WithValueField(14, 8, out totalBitsRx, name: "TOTAL_BITS_RX")
                    .WithValueField(22, 4, name: "OUT_EN")
                    .WithReservedBits(26, 6)
                    .WithWriteCallback((_, __) => HandleCommControlWrite())
                },

                {(long)Registers.ClockControl, new DoubleWordRegister(this)
                    .WithValueField(0, 32, name: "CLK_CONTROL")
                },

                // TXREG: writing loads TOTAL_BITS_TX/8 bytes (LSB first) into the TX FIFO.
                {(long)Registers.TransmitData, new DoubleWordRegister(this)
                    .WithValueField(0, 32, FieldMode.Write, name: "TX_DATA",
                        writeCallback: (_, val) => HandleTransmitWrite((uint)val))
                },

                // RXREG: reading pops TOTAL_BITS_RX/8 bytes (LSB first) from the RX FIFO.
                {(long)Registers.ReceiveData, new DoubleWordRegister(this)
                    .WithValueField(0, 32, FieldMode.Read, name: "RX_DATA",
                        valueProviderCallback: _ => HandleReceiveRead())
                },

                {(long)Registers.InterruptEnable, new DoubleWordRegister(this)
                    .WithValueField(0, 19, out interruptEnable, name: "INTR_EN")
                    .WithReservedBits(19, 13)
                    .WithWriteCallback((_, __) => UpdateInterrupts())
                },

                {(long)Registers.FifoStatus, new DoubleWordRegister(this)
                    .WithValueField(0, 32, FieldMode.Read, name: "FIFO_STATUS",
                        valueProviderCallback: _ => ComputeFifoStatus())
                },

                {(long)Registers.CommStatus, new DoubleWordRegister(this)
                    .WithValueField(0, 32, FieldMode.Read, name: "COMM_STATUS",
                        valueProviderCallback: _ => ComputeCommStatus())
                },

                {(long)Registers.InputQualification, new DoubleWordRegister(this)
                    .WithValueField(0, 8, name: "INQUAL")
                    .WithReservedBits(8, 24)
                },
            };
            registers = new DoubleWordRegisterCollection(this, registersMap);
        }

        public uint ReadDoubleWord(long offset)
        {
            return registers.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            registers.Write(offset, value);
        }

        public override void Reset()
        {
            registers.Reset();
            txFifo.Clear();
            rxFifo.Clear();
            overrun = false;
            wasEnabled = false;
            UpdateInterrupts();
        }

        public long Size => 0x100;

        public GPIO IRQ { get; } = new GPIO();

        private void HandleCommControlWrite()
        {
            // ENABLE falling edge ends the frame: deassert chip-select on the connected slave.
            // (The driver writes COMMCTRL=0 to release the bus at the end of a transfer.)
            if(wasEnabled && !enable.Value)
            {
                RegisteredPeripheral?.FinishTransmission();
            }
            wasEnabled = enable.Value;
            TryDrainTxFifo();
        }

        private void HandleTransmitWrite(uint value)
        {
            var count = ByteCount(totalBitsTx.Value);
            for(var i = 0; i < count; i++)
            {
                txFifo.Enqueue((byte)(value >> (8 * i)));
            }
            TryDrainTxFifo();
        }

        private void TryDrainTxFifo()
        {
            // The controller shifts out queued bytes only while ENABLE is set. Every TX byte
            // clocks one RX byte back (SPI is inherently full-duplex).
            if(!enable.Value)
            {
                return;
            }
            while(txFifo.Count > 0)
            {
                var outByte = txFifo.Dequeue();
                var inByte = RegisteredPeripheral != null ? RegisteredPeripheral.Transmit(outByte) : (byte)0;
                if(rxFifo.Count >= FifoDepth)
                {
                    overrun = true;
                    this.Log(LogLevel.Warning, "RX FIFO overrun");
                }
                else
                {
                    rxFifo.Enqueue(inByte);
                }
            }
            UpdateInterrupts();
        }

        private uint HandleReceiveRead()
        {
            var count = ByteCount(totalBitsRx.Value);
            uint result = 0;
            for(var i = 0; i < count && rxFifo.Count > 0; i++)
            {
                result |= (uint)rxFifo.Dequeue() << (8 * i);
            }
            UpdateInterrupts();
            return result;
        }

        private uint ComputeFifoStatus()
        {
            uint value = 0;
            if(txFifo.Count == 0)
            {
                value |= 1u << 0;   // TX_EMPTY
            }
            if(txFifo.Count >= FifoDepth)
            {
                value |= 1u << 8;   // TX_FULL
            }
            if(rxFifo.Count == 0)
            {
                value |= 1u << 9;   // RX_EMPTY
            }
            if(rxFifo.Count >= FifoDepth)
            {
                value |= 1u << 17;  // RX_FULL
            }
            return value;
        }

        private uint ComputeCommStatus()
        {
            // BUSY (bit 0) is never set: transfers complete instantaneously in the model, so the
            // driver's "wait while BUSY" poll falls straight through.
            uint value = 0;
            value |= (uint)Math.Min(txFifo.Count, 7) << 3;  // TX_FIFO level
            value |= (uint)Math.Min(rxFifo.Count, 7) << 6;  // RX_FIFO level
            if(overrun)
            {
                value |= 1u << 9;   // OVR
            }
            return value;
        }

        private void UpdateInterrupts()
        {
            // INTR_EN bit positions mirror FIFOSTS. TX_EMPTY is effectively always asserted, so an
            // enabled TX_EMPTY interrupt is level-high (same caveat as the UART model - firmware is
            // expected to gate that enable around actual transfers).
            uint status = 0;
            if(txFifo.Count == 0)
            {
                status |= 1u << 0;   // TX_EMPTY
            }
            if(txFifo.Count >= FifoDepth)
            {
                status |= 1u << 8;   // TX_FULL
            }
            if(rxFifo.Count == 0)
            {
                status |= 1u << 9;   // RX_EMPTY
            }
            if(rxFifo.Count >= FifoDepth)
            {
                status |= 1u << 17;  // RX_FULL
            }
            if(overrun)
            {
                status |= 1u << 18;  // RX_OVERRUN
            }
            IRQ.Set((((uint)interruptEnable.Value) & status) != 0);
        }

        private static int ByteCount(ulong totalBits)
        {
            if(totalBits == 0)
            {
                return 1;
            }
            var bytes = (int)((totalBits + 7) / 8);
            return Math.Max(1, Math.Min(bytes, 4));
        }

        private readonly DoubleWordRegisterCollection registers;
        private readonly Queue<byte> txFifo;
        private readonly Queue<byte> rxFifo;

        private bool overrun;
        private bool wasEnabled;

        private IFlagRegisterField enable;
        private IValueRegisterField totalBitsTx;
        private IValueRegisterField totalBitsRx;
        private IValueRegisterField interruptEnable;

        private const int FifoDepth = 32;   // spi_shakti.h: FIFO_DEPTH_8 == 32

        private enum Registers : long
        {
            CommControl = 0x00,
            ClockControl = 0x04,
            TransmitData = 0x08,
            ReceiveData = 0x0C,
            InterruptEnable = 0x10,
            FifoStatus = 0x14,
            CommStatus = 0x18,
            InputQualification = 0x1C,
        }
    }
}
