#pragma once

#include <cstdlib>

constexpr int FLASH_COMPLETE = 0;
inline void FLASH_Unlock() { std::abort(); }
inline void FLASH_Lock() { std::abort(); }
inline int FLASH_ProgramHalfWord(uint32_t, uint16_t) { std::abort(); }
inline int FLASH_ErasePage(uint32_t) { std::abort(); }
