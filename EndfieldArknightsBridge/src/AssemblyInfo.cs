using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
#if ARKNIGHTS_ONLY
[assembly: AssemblyTitle("Arknights Steam Bridge")]
[assembly: AssemblyDescription("Launch Arknights from the Steam library entry for Endfield.")]
#else
[assembly: AssemblyTitle("Endfield Steam Bridge")]
[assembly: AssemblyDescription("Use the official Chinese Endfield client from its Steam library entry.")]
#endif
[assembly: AssemblyCompany("Endfield Steam Bridge contributors")]
[assembly: AssemblyProduct("Endfield Steam Bridge")]
[assembly: AssemblyCopyright("Copyright © 2026 Endfield Steam Bridge contributors")]
[assembly: AssemblyVersion("0.3.5.0")]
[assembly: AssemblyFileVersion("0.3.5.0")]
[assembly: ComVisible(false)]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]
