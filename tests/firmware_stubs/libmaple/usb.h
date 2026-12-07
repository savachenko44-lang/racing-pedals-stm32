#pragma once

struct UsbRegisters { uint16_t EP[2] = {0x20, 0x20}; };
static UsbRegisters usbRegisters;
static UsbRegisters *const USB_BASE = &usbRegisters;
constexpr uint16_t USB_EP_STAT_TX = 0x30;
constexpr uint16_t USB_EP_STAT_TX_NAK = 0x20;
constexpr uint16_t USB_EP_CTR_TX = 0x80;
