//
// Copyright (c) 2010-2026 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.
//
// Model of the Mindgrove / Shakti I2C controller used by the MGS2401 (Shakti C-Class) at
// 0x44000 (I2C0) and 0x44100 (I2C1). PLIC sources 51 / 52.
//
// The controller is a Philips PCF8584-style master. The register map is confirmed by TWO
// independent Mindgrove-authoritative sources that agree (the I2C block is stable across the
// V1.3 -> April-2026 revision, unlike the UART):
//   - Shakti SoC Device Register Manual V1.3, "I2C Registers" (pp.14-16) - authoritative
//     bit-level layout of CONTROL (0x08) and STATUS (0x18).
//   - drivers/i2c/i2c_secure_iot.c (Mindgrove zephyr fork, branch s2401-plic-fix @717d82ce5,
//     "shakti,i2c0"; orig. i2c_v2_driver.c) - register offsets + START/STOP/ACK protocol.
// Cross-checked against nuttx secure_iot_reg.h I2C_Type. See docs/15 (the I2C "dropped" open
// item is now reopened: a real driver exists) and docs/14 (the same UART authoring recipe).
//
// Register map (accessed as 32-bit; only the low byte of each is meaningful):
//   0x00 PRESCALE (R/W, 8b)   System-clock divider: prescaler_clk = sysclk / (PRESCALE+1)
//   0x08 CONTROL  (R/W, 8b)   ACK[0] STO[1] STA[2] ENI[3] ES2[4] ES1[5] ESO[6] PIN[7]
//   0x10 DATA     (R/W, 8b)   S0 data/address shift register
//   0x18 STATUS   (R,   8b)   BB[0] LAB[1] AAS[2] LRB[3] BER[4] STS[5] 0[6] INI/PIN[7]
//   0x38 SCL      (R/W, 8b)   SCL divider: scl_clk = prescaler_clk / (SCL+1)
//
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.I2C
{
    // Registers are 32-bit but firmware also reads STATUS/DATA as single bytes, so we model the
    // block as a double-word peripheral and let the bus synthesize narrower accesses.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class Shakti_I2C : SimpleContainer<II2CPeripheral>, IDoubleWordPeripheral, IKnownSize
    {
        public Shakti_I2C(IMachine machine) : base(machine)
        {
            fromSlave = new Queue<byte>();
            toSlave = new Queue<byte>();

            var registersMap = new Dictionary<long, DoubleWordRegister>
            {
                {(long)Registers.Prescale, new DoubleWordRegister(this)
                    .WithValueField(0, 8, name: "PRESCALE")
                    .WithReservedBits(8, 24)
                },

                // CONTROL (write side of the PCF8584 S1 register). Writing STA/STO drives the bus.
                {(long)Registers.Control, new DoubleWordRegister(this)
                    .WithFlag(0, name: "ACK")
                    .WithFlag(1, out stopFlag, name: "STO")
                    .WithFlag(2, out startFlag, name: "STA")
                    .WithFlag(3, out interruptEnable, name: "ENI")
                    .WithFlag(4, name: "ES2")
                    .WithFlag(5, name: "ES1")
                    .WithFlag(6, out serialOutputEnable, name: "ESO")
                    .WithFlag(7, out pinControl, name: "PIN")
                    .WithReservedBits(8, 24)
                    .WithWriteCallback((_, __) => HandleControlWrite())
                },

                // DATA (S0): write = byte to shift out (address before START, data after);
                // read = next byte received from the addressed slave.
                {(long)Registers.Data, new DoubleWordRegister(this)
                    .WithValueField(0, 8, out dataRegister, name: "DATA",
                        valueProviderCallback: _ => ReadData(),
                        writeCallback: (_, val) => WriteData((byte)val))
                    .WithReservedBits(8, 24)
                },

                // STATUS (read side of S1), computed live.
                {(long)Registers.Status, new DoubleWordRegister(this)
                    // BB: 1 == bus free / idle, 0 == transaction in progress (manual: "0 indicates
                    // the bus is busy"). Matches the driver's bit-0 "wait till bus free" poll.
                    .WithFlag(0, FieldMode.Read, valueProviderCallback: _ => !transactionActive, name: "BB")
                    .WithFlag(1, FieldMode.Read, valueProviderCallback: _ => false, name: "LAB")
                    .WithFlag(2, FieldMode.Read, valueProviderCallback: _ => false, name: "AAS")
                    // LRB: last received ACK bit. 0 == slave ACKed (present), 1 == NACK.
                    .WithFlag(3, FieldMode.Read, valueProviderCallback: _ => !lastByteAcked, name: "LRB")
                    .WithFlag(4, FieldMode.Read, valueProviderCallback: _ => false, name: "BER")
                    .WithFlag(5, FieldMode.Read, valueProviderCallback: _ => false, name: "STS")
                    .WithReservedBits(6, 1)
                    // INI/PIN: high while a byte transfer is in progress. Transfers are
                    // instantaneous here, so a byte is always "done" (0). Firmware seen here polls
                    // BB (bit 0), not this bit.
                    .WithFlag(7, FieldMode.Read, valueProviderCallback: _ => false, name: "INI")
                    .WithReservedBits(8, 24)
                },

                {(long)Registers.SclDivider, new DoubleWordRegister(this)
                    .WithValueField(0, 8, name: "SCL")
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
            ResetTransaction();
            pendingInterrupt = false;
            UpdateInterrupts();
        }

        public long Size => 0x100;

        public GPIO IRQ { get; } = new GPIO();

        private void HandleControlWrite()
        {
            // A control write acknowledges any pending byte-complete interrupt (PIN reset).
            pendingInterrupt = false;

            if(startFlag.Value)
            {
                GenerateStart();
            }
            else if(stopFlag.Value)
            {
                GenerateStop();
            }
            else if(pinControl.Value && !serialOutputEnable.Value)
            {
                // PIN=1 with ESO=0 is the manual's software reset ("registers can be initialized").
                // START/STOP also assert PIN but with ESO=1, so they are excluded above.
                ResetTransaction();
            }
            UpdateInterrupts();
        }

        private void GenerateStart()
        {
            // A repeated START flushes any bytes buffered for the previously-addressed slave.
            if(transactionActive)
            {
                FlushToSlave();
            }
            // The address byte (slaveAddr<<1 | R/W) was written to DATA just before this START.
            var address = (int)(dataRegister.Value >> 1);
            readMode = (dataRegister.Value & 0x1) != 0;
            fromSlave.Clear();
            transactionActive = true;

            selectedSlave = ChildCollection.TryGetValue(address, out var child) ? child : null;
            if(selectedSlave == null)
            {
                this.Log(LogLevel.Warning, "START to unregistered I2C slave 0x{0:X2}", address);
                lastByteAcked = false;
                return;
            }
            lastByteAcked = true;
            pendingInterrupt = true;
            this.Log(LogLevel.Noisy, "START slave 0x{0:X2} {1}", address, readMode ? "read" : "write");
        }

        private void GenerateStop()
        {
            if(!transactionActive)
            {
                this.Log(LogLevel.Warning, "STOP with no active transaction");
                return;
            }
            FlushToSlave();
            selectedSlave?.FinishTransmission();
            ResetTransaction();
            this.Log(LogLevel.Noisy, "STOP");
        }

        private void WriteData(byte value)
        {
            // Before START this is the address latch (consumed by GenerateStart); after START, in
            // the write phase, it is a data byte. Renode II2CPeripheral slaves expect a whole
            // transaction in one Write(), so bytes are buffered and flushed on STOP / repeated START
            // (mirrors OpenCoresI2C).
            if(!transactionActive || selectedSlave == null || readMode)
            {
                return;
            }
            toSlave.Enqueue(value);
            lastByteAcked = true;
            pendingInterrupt = true;
            UpdateInterrupts();
        }

        private void FlushToSlave()
        {
            if(toSlave.Count == 0 || selectedSlave == null)
            {
                return;
            }
            selectedSlave.Write(toSlave.ToArray());
            toSlave.Clear();
        }

        private byte ReadData()
        {
            if(!transactionActive || !readMode || selectedSlave == null)
            {
                return (byte)dataRegister.Value;
            }
            if(fromSlave.Count == 0)
            {
                foreach(var b in selectedSlave.Read())
                {
                    fromSlave.Enqueue(b);
                }
            }
            if(fromSlave.Count == 0)
            {
                this.Log(LogLevel.Warning, "Reading from slave with no data available");
                return 0;
            }
            pendingInterrupt = true;
            return fromSlave.Dequeue();
        }

        private void ResetTransaction()
        {
            selectedSlave = null;
            transactionActive = false;
            readMode = false;
            lastByteAcked = false;
            fromSlave.Clear();
            toSlave.Clear();
        }

        private void UpdateInterrupts()
        {
            IRQ.Set(interruptEnable.Value && pendingInterrupt);
        }

        private readonly DoubleWordRegisterCollection registers;
        private readonly Queue<byte> fromSlave;
        private readonly Queue<byte> toSlave;

        private II2CPeripheral selectedSlave;
        private bool transactionActive;
        private bool readMode;
        private bool lastByteAcked;
        private bool pendingInterrupt;

        private IValueRegisterField dataRegister;
        private IFlagRegisterField stopFlag;
        private IFlagRegisterField startFlag;
        private IFlagRegisterField interruptEnable;
        private IFlagRegisterField serialOutputEnable;
        private IFlagRegisterField pinControl;

        private enum Registers : long
        {
            Prescale = 0x00,
            Control = 0x08,
            Data = 0x10,
            Status = 0x18,
            SclDivider = 0x38,
        }
    }
}
