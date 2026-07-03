//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// Model of the Shakti / Mindgrove UART used by the MGS2401 (Shakti C-Class) at
// 0x11300..0x11700 (UART0..UART4).
//
// The register layout follows the April-2026 silicon sources, which SUPERSEDE the older
// "Shakti SoC Device Register Manual V1.3" (that manual put RX_THRESHOLD at 0x20 and had an
// input-qualification-cycles register at 0x1C; neither exists on the current part):
//   - secure_iot_reg.h, UART_Type (SVDConv-generated CMSIS header, Mindgrove nuttx fork,
//     edited 2026-04-10) - authoritative register/field map.
//   - drivers/tty/serial/serial-secure_iot.c (Mindgrove linux fork, 2026-05-07): RX_THRESHOLD
//     at 0x1C, RX FIFO depth 32, RX_ALMOST_FULL == STATUS bit 8.
// See docs/14-shakti-uart-model.md (original write-up) plus the MGS2401 provenance doc for the
// full source list and date audit.
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.UART
{
    // The block mixes 8/16/32-bit registers. We model it as a double-word peripheral and
    // let the bus synthesize narrower accesses (e.g. an 8-bit STATUS read, a 16-bit BAUD
    // write) into double-word ones, so they reach the handlers below without warnings.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class Shakti_UART : UARTBase, IDoubleWordPeripheral, IKnownSize
    {
        public Shakti_UART(IMachine machine, ulong frequency = 50000000) : base(machine)
        {
            this.frequency = frequency;
            var registersMap = new Dictionary<long, DoubleWordRegister>
            {
                {(long)Registers.Baud, new DoubleWordRegister(this)
                    .WithValueField(0, 16, out baudField, name: "BAUD")
                    .WithReservedBits(16, 16)
                },
                // TX_REG (write only): low 8 bits are the character to transmit.
                {(long)Registers.TransmitData, new DoubleWordRegister(this)
                    .WithValueField(0, 8, FieldMode.Write, name: "TX_DATA",
                        writeCallback: (_, b) => TransmitCharacter((byte)b))
                    .WithReservedBits(8, 24)
                    .WithWriteCallback((_, __) => UpdateInterrupts())
                },
                // RCV_REG (read only): reading dequeues one character.
                {(long)Registers.ReceiveData, new DoubleWordRegister(this)
                    .WithValueField(0, 8, FieldMode.Read, name: "RX_DATA",
                        valueProviderCallback: _ => { TryGetCharacter(out var c); return c; })
                    .WithReservedBits(8, 24)
                    .WithReadCallback((_, __) => UpdateInterrupts())
                },
                // STATUS (read only): TX is instantaneous, so it is always empty / never full and
                // always ready to accept output. RX_ALMOST_FULL (bit 8) tracks the RX_THRESHOLD level.
                {(long)Registers.Status, new DoubleWordRegister(this)
                    .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => true, name: "TX_EMPTY")
                    .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => false, name: "TX_FULL")
                    .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => Count > 0, name: "RX_NOT_EMPTY")
                    .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => Count >= FifoDepth, name: "RX_FULL")
                    .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => false, name: "PARITY_ERROR")
                    .WithFlag(5, FieldMode.Read, valueProviderCallback: _ => false, name: "OVERRUN")
                    .WithFlag(6, FieldMode.Read, valueProviderCallback: _ => false, name: "FRAME_ERROR")
                    .WithFlag(7, FieldMode.Read, valueProviderCallback: _ => false, name: "BREAK_ERROR")
                    .WithFlag(8, FieldMode.Read, valueProviderCallback: _ => (ulong)Count > rxThresholdField.Value, name: "RX_ALMOST_FULL")
                    .WithFlag(9, FieldMode.Read, valueProviderCallback: _ => true, name: "OUTP_READY")
                    .WithFlag(10, FieldMode.Read, valueProviderCallback: _ => true, name: "CAN_TAKE_INPUT")
                    .WithReservedBits(11, 21)
                },
                {(long)Registers.Delay, new DoubleWordRegister(this)
                    .WithValueField(0, 16, out delayField, name: "DELAY")
                    .WithReservedBits(16, 16)
                },
                // CONTROL: bit 0 reserved, STOP_BITS[2:1], PARITY[4:3], CHAR_SIZE[6:5]
                // (00=8/01=7/10=6/11=5 bits), TX_THRESH[9:7], RX_THRESH[12:10], PULLUP_EN[13].
                {(long)Registers.Control, new DoubleWordRegister(this)
                    .WithReservedBits(0, 1)
                    .WithEnumField(1, 2, out stopBitsField, name: "STOP_BITS")
                    .WithEnumField(3, 2, out parityField, name: "PARITY")
                    .WithValueField(5, 2, name: "CHAR_SIZE")
                    .WithValueField(7, 3, name: "TX_THRESH")
                    .WithValueField(10, 3, name: "RX_THRESH")
                    .WithFlag(13, name: "PULLUP_EN")
                    .WithReservedBits(14, 18)
                },
                // IEN: one interrupt-enable per STATUS condition (bit 8 = RX threshold).
                {(long)Registers.InterruptEnable, new DoubleWordRegister(this)
                    .WithFlag(0, out enableTxEmpty, name: "EN_TX_EMPTY")
                    .WithFlag(1, out enableTxFull, name: "EN_TX_FULL")
                    .WithFlag(2, out enableRxNotEmpty, name: "EN_RX_NOT_EMPTY")
                    .WithFlag(3, out enableRxFull, name: "EN_RX_FULL")
                    .WithFlag(4, name: "EN_PARITY_ERROR")
                    .WithFlag(5, name: "EN_OVERRUN")
                    .WithFlag(6, name: "EN_FRAME_ERROR")
                    .WithFlag(7, name: "EN_BREAK_ERROR")
                    .WithFlag(8, out enableRxThreshold, name: "EN_RX_ALMOST_FULL")
                    .WithReservedBits(9, 23)
                    .WithWriteCallback((_, __) => UpdateInterrupts())
                },
                {(long)Registers.ReceiveThreshold, new DoubleWordRegister(this)
                    .WithValueField(0, 8, out rxThresholdField, name: "RX_THRESHOLD")
                    .WithReservedBits(8, 24)
                },
            };
            registers = new DoubleWordRegisterCollection(this, registersMap);
        }

        public override void Reset()
        {
            base.Reset();
            registers.Reset();
            UpdateInterrupts();
        }

        public uint ReadDoubleWord(long offset)
        {
            return registers.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            registers.Write(offset, value);
        }

        public long Size => 0x100;

        public GPIO IRQ { get; } = new GPIO();

        public override Bits StopBits
        {
            get
            {
                switch(stopBitsField.Value)
                {
                    case StopBitsControl.OneAndHalf:
                        return Bits.OneAndAHalf;
                    case StopBitsControl.Two:
                        return Bits.Two;
                    default:
                        return Bits.One;
                }
            }
        }

        public override Parity ParityBit
        {
            get
            {
                switch(parityField.Value)
                {
                    case ParityControl.Odd:
                        return Parity.Odd;
                    case ParityControl.Even:
                        return Parity.Even;
                    default:
                        return Parity.None;
                }
            }
        }

        public override uint BaudRate => baudField.Value == 0 ? 0 : (uint)(frequency / (16 * baudField.Value));

        // A character arriving from the host is enqueued by UARTBase; re-evaluate RX interrupts.
        protected override void CharWritten() => UpdateInterrupts();

        protected override void QueueEmptied() => UpdateInterrupts();

        private void UpdateInterrupts()
        {
            // TX is instantaneous: TX_EMPTY is permanently asserted, TX_FULL never is. Firmware
            // that leaves EN_TX_EMPTY set will therefore see a level-high IRQ - hardware-faithful,
            // but such firmware is expected to gate the enable around actual transmits.
            var irq = enableTxEmpty.Value
                || (enableRxNotEmpty.Value && Count > 0)
                || (enableRxFull.Value && Count >= FifoDepth)
                || (enableRxThreshold.Value && (ulong)Count > rxThresholdField.Value);
            IRQ.Set(irq);
        }

        private readonly ulong frequency;
        private readonly DoubleWordRegisterCollection registers;

        private IValueRegisterField baudField;
        private IValueRegisterField delayField;
        private IValueRegisterField rxThresholdField;
        private IEnumRegisterField<StopBitsControl> stopBitsField;
        private IEnumRegisterField<ParityControl> parityField;
        private IFlagRegisterField enableTxEmpty;
        private IFlagRegisterField enableTxFull;
        private IFlagRegisterField enableRxNotEmpty;
        private IFlagRegisterField enableRxFull;
        private IFlagRegisterField enableRxThreshold;

        private const int FifoDepth = 32;

        private enum Registers : long
        {
            Baud = 0x00,
            TransmitData = 0x04,
            ReceiveData = 0x08,
            Status = 0x0C,
            Delay = 0x10,
            Control = 0x14,
            InterruptEnable = 0x18,
            ReceiveThreshold = 0x1C,
        }

        private enum StopBitsControl
        {
            One = 0b00,
            OneAndHalf = 0b01,
            Two = 0b10,
            Reserved = 0b11,
        }

        private enum ParityControl
        {
            None = 0b00,
            Odd = 0b01,
            Even = 0b10,
            Undefined = 0b11,
        }
    }
}
