#pragma once
#include <string>

// Offers FreeRDP a microphone chosen by name: its own source for Windows records only the default one, and that is the owner's.
void offerMicrophone(const std::wstring& name, void (*say)(const std::string&));
