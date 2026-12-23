#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

// Neither the watchdog nor the worker inherits the launching process's handles.
// Task Scheduler waits for the watchdog, while the CLI detaches the worker.
void WINAPI LauncherMain(void)
{
    int count;
    wchar_t **arguments = CommandLineToArgvW(GetCommandLineW(), &count);
    DWORD result = ERROR_INVALID_PARAMETER;

    BOOL worker = arguments && count == 4 && lstrcmpW(arguments[3], L"worker") == 0;
    if (arguments && (count == 3 || worker) && lstrlenW(arguments[1]) > 0 && lstrlenW(arguments[1]) < 32720 &&
        lstrlenW(arguments[2]) > 0 && SetEnvironmentVariableW(L"LOCALAPPDATA", arguments[2])) {
        const wchar_t *suffix = worker ? L"\" monitor --quiet --background" : L"\" collector ensure";
        SIZE_T characters = (SIZE_T)lstrlenW(arguments[1]) + (SIZE_T)lstrlenW(suffix) + 2;
        wchar_t *command = LocalAlloc(LMEM_FIXED, characters * sizeof(wchar_t));
        if (command) {
            STARTUPINFOW startup;
            PROCESS_INFORMATION child;
            SecureZeroMemory(&startup, sizeof(startup));
            startup.cb = sizeof(startup);
            lstrcpyW(command, L"\"");
            lstrcatW(command, arguments[1]);
            lstrcatW(command, suffix);
            if (CreateProcessW(arguments[1], command, NULL, NULL, FALSE, CREATE_NO_WINDOW,
                               NULL, NULL, &startup, &child)) {
                CloseHandle(child.hThread);
                result = ERROR_SUCCESS;
                if (!worker && (WaitForSingleObject(child.hProcess, INFINITE) == WAIT_FAILED ||
                    !GetExitCodeProcess(child.hProcess, &result))) result = GetLastError();
                CloseHandle(child.hProcess);
            } else {
                result = GetLastError();
            }
            LocalFree(command);
        } else {
            result = ERROR_OUTOFMEMORY;
        }
    }
    if (arguments) LocalFree(arguments);
    ExitProcess(result);
}
