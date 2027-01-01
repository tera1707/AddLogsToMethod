#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <Windows.h>
#include <ShlObj.h>
#include <ObjBase.h>

#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <system_error>
#include <vector>

#pragma comment(lib, "Shell32.lib")
#pragma comment(lib, "Ole32.lib")
#pragma comment(lib, "User32.lib")

namespace method_call_weaver
{
    inline void SendToMethodDisplayGui(const wchar_t* functionName)
    {
        HWND windowHandle = FindWindowW(
            nullptr,
            L"2B8B01E9-5CB0-4C20-905D-CBE22D1C0672_MethodDisplayGui");
        if (windowHandle == nullptr)
        {
            return;
        }

        const size_t messageLength = wcslen(functionName);
        if (messageLength > (MAXDWORD - 1) / sizeof(wchar_t))
        {
            return;
        }

        const DWORD byteCount = static_cast<DWORD>(
            (messageLength + 1) * sizeof(wchar_t));
        void* buffer = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, byteCount);
        if (buffer == nullptr)
        {
            return;
        }

        memcpy(buffer, functionName, byteCount);
        COPYDATASTRUCT copyData
        {
            0,
            byteCount,
            buffer
        };

        SendMessageW(
            windowHandle,
            WM_COPYDATA,
            0,
            reinterpret_cast<LPARAM>(&copyData));

        HeapFree(GetProcessHeap(), 0, buffer);
    }

    class HandleGuard
    {
    public:
        explicit HandleGuard(HANDLE handle) noexcept : handle_(handle) {}
        HandleGuard(const HandleGuard&) = delete;
        HandleGuard& operator=(const HandleGuard&) = delete;

        ~HandleGuard()
        {
            if (handle_ != nullptr && handle_ != INVALID_HANDLE_VALUE)
            {
                CloseHandle(handle_);
            }
        }

        HANDLE Get() const noexcept
        {
            return handle_;
        }

    private:
        HANDLE handle_;
    };

    class MutexGuard
    {
    public:
        explicit MutexGuard(const wchar_t* name)
        {
            handle_ = CreateMutexW(nullptr, FALSE, name);
            if (handle_ == nullptr)
            {
                throw std::system_error(
                    static_cast<int>(GetLastError()),
                    std::system_category(),
                    "CreateMutexW failed");
            }

            const DWORD waitResult = WaitForSingleObject(handle_, INFINITE);
            if (waitResult == WAIT_OBJECT_0 || waitResult == WAIT_ABANDONED)
            {
                ownsMutex_ = true;
                return;
            }

            const DWORD error = waitResult == WAIT_FAILED ? GetLastError() : ERROR_GEN_FAILURE;
            CloseHandle(handle_);
            handle_ = nullptr;
            throw std::system_error(
                static_cast<int>(error),
                std::system_category(),
                "WaitForSingleObject failed");
        }

        MutexGuard(const MutexGuard&) = delete;
        MutexGuard& operator=(const MutexGuard&) = delete;

        ~MutexGuard()
        {
            if (ownsMutex_)
            {
                ReleaseMutex(handle_);
            }
            if (handle_ != nullptr)
            {
                CloseHandle(handle_);
            }
        }

    private:
        HANDLE handle_ = nullptr;
        bool ownsMutex_ = false;
    };

    inline std::wstring GetDesktopDirectory()
    {
        PWSTR desktopPath = nullptr;
        const HRESULT result = SHGetKnownFolderPath(FOLDERID_Desktop, KF_FLAG_DEFAULT, nullptr, &desktopPath);
        if (FAILED(result))
        {
            throw std::system_error(
                static_cast<int>(HRESULT_CODE(result)),
                std::system_category(),
                "SHGetKnownFolderPath failed");
        }

        std::wstring path(desktopPath);
        CoTaskMemFree(desktopPath);
        return path;
    }

    inline const std::wstring& GetProcessName()
    {
        static const std::wstring processName = []()
        {
            for (size_t capacity = 512; capacity <= 32768; capacity *= 2)
            {
                std::vector<wchar_t> executablePath(capacity);
                const DWORD length = GetModuleFileNameW(
                    nullptr,
                    executablePath.data(),
                    static_cast<DWORD>(executablePath.size()));
                if (length == 0)
                {
                    throw std::system_error(
                        static_cast<int>(GetLastError()),
                        std::system_category(),
                        "GetModuleFileNameW failed");
                }

                if (length < executablePath.size())
                {
                    const std::wstring fullPath(executablePath.data(), length);
                    const size_t separator = fullPath.find_last_of(L"\\/");
                    return fullPath.substr(separator == std::wstring::npos ? 0 : separator + 1);
                }
            }

            throw std::system_error(
                ERROR_INSUFFICIENT_BUFFER,
                std::system_category(),
                "GetModuleFileNameW returned a truncated path");
        }();

        return processName;
    }

    inline void Write(const wchar_t* functionName)
    {
        SYSTEMTIME now{};
        GetLocalTime(&now);

        wchar_t copyDataMessage[1024]{};
        const int copyDataMessageLength = swprintf_s(
            copyDataMessage,
            _countof(copyDataMessage),
            L"%ls %ls",
            GetProcessName().c_str(),
            functionName);
        if (copyDataMessageLength < 0)
        {
            throw std::runtime_error("Could not format the MethodDisplayGui message.");
        }

        SendToMethodDisplayGui(copyDataMessage);

        wchar_t message[1024]{};
        const int messageLength = swprintf_s(
            message,
            _countof(message),
            L"%02u:%02u:%02u.%03u %ls %ls",
            now.wHour,
            now.wMinute,
            now.wSecond,
            now.wMilliseconds,
            GetProcessName().c_str(),
            functionName);
        if (messageLength < 0)
        {
            throw std::runtime_error("Could not format the method log message.");
        }

        OutputDebugStringW(message);
        OutputDebugStringW(L"\r\n");

        const std::wstring logDirectory = GetDesktopDirectory() + L"\\Log";
        if (!CreateDirectoryW(logDirectory.c_str(), nullptr))
        {
            const DWORD error = GetLastError();
            if (error != ERROR_ALREADY_EXISTS)
            {
                throw std::system_error(
                    static_cast<int>(error),
                    std::system_category(),
                    "CreateDirectoryW failed");
            }

            const DWORD attributes = GetFileAttributesW(logDirectory.c_str());
            if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
            {
                throw std::system_error(
                    static_cast<int>(GetLastError()),
                    std::system_category(),
                    "The log path exists but is not a directory");
            }
        }

        const std::wstring logPath = logDirectory + L"\\MethodExecuteLog.log";
        MutexGuard mutex(L"Local\\AddLogsToMethod.MethodExecuteLog");
        HandleGuard file(CreateFileW(
            logPath.c_str(),
            FILE_APPEND_DATA,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr,
            OPEN_ALWAYS,
            FILE_ATTRIBUTE_NORMAL,
            nullptr));
        if (file.Get() == INVALID_HANDLE_VALUE)
        {
            throw std::system_error(
                static_cast<int>(GetLastError()),
                std::system_category(),
                "CreateFileW failed");
        }

        const std::wstring line = std::wstring(message, messageLength) + L"\r\n";
        const int utf8Length = WideCharToMultiByte(
            CP_UTF8,
            WC_ERR_INVALID_CHARS,
            line.data(),
            static_cast<int>(line.size()),
            nullptr,
            0,
            nullptr,
            nullptr);
        if (utf8Length == 0)
        {
            throw std::system_error(
                static_cast<int>(GetLastError()),
                std::system_category(),
                "WideCharToMultiByte failed");
        }

        std::vector<char> utf8(static_cast<size_t>(utf8Length));
        if (WideCharToMultiByte(
                CP_UTF8,
                WC_ERR_INVALID_CHARS,
                line.data(),
                static_cast<int>(line.size()),
                utf8.data(),
                utf8Length,
                nullptr,
                nullptr) == 0)
        {
            throw std::system_error(
                static_cast<int>(GetLastError()),
                std::system_category(),
                "WideCharToMultiByte failed");
        }

        const DWORD totalBytes = static_cast<DWORD>(utf8.size());
        DWORD totalWritten = 0;
        while (totalWritten < totalBytes)
        {
                DWORD bytesWritten = 0;
                if (!WriteFile(
                        file.Get(),
                        utf8.data() + totalWritten,
                        totalBytes - totalWritten,
                        &bytesWritten,
                        nullptr))
                {
                    throw std::system_error(
                        static_cast<int>(GetLastError()),
                        std::system_category(),
                        "WriteFile failed");
                }

                if (bytesWritten == 0)
                {
                    throw std::system_error(
                        ERROR_WRITE_FAULT,
                        std::system_category(),
                        "WriteFile did not write any bytes");
                }

                totalWritten += bytesWritten;
        }
    }
}
