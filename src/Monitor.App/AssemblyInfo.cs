using System.Runtime.InteropServices;

// 昇格したセンサー ホストも同じ exe で動く（B-19）。ネイティブの DLL は System32 からだけ読み、exe と同じフォルダーの DLL を拾わない。
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
