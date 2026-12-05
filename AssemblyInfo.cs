using System.Runtime.Versioning;

// 采样实现依赖 Windows 系统 API，显式声明平台避免调用方误判。
[assembly: SupportedOSPlatform("windows")]
