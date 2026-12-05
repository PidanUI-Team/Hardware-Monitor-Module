using System.Reflection;
using System.Runtime.Versioning;

[assembly: AssemblyVersion("1.0.0.1")]
[assembly: AssemblyFileVersion("1.0.0.1")]

// 采样实现依赖 Windows 系统 API，显式声明平台避免调用方误判。
[assembly: SupportedOSPlatform("windows")]
