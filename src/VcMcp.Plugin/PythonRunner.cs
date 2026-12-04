// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Caliburn.Micro;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// Runs Python 3 code in Visual Components and returns output, result and errors.
    /// Run and Call must be called on the UI thread, Interrupt from another thread.
    /// </summary>
    public static class PythonRunner
    {
        private static readonly string WorkDir = Path.Combine(Path.GetTempPath(), "VcMcp");
        private static string libFile;

        /// <summary>True while Python code is running.</summary>
        public static volatile bool IsRunning;

        private static uint uiThreadId;

        // The wrapper captures stdout/stderr and writes the result as JSON to a file.
        // The variables of the user code persist between calls (builtins._vcmcp_globals).
        private const string Wrapper = @"
import sys, io, json, traceback, builtins
# VC registers every executed file as a module and still needs it right after the run, so the modules of FINISHED
# earlier calls are removed here; otherwise each call would stay in sys.modules for good
for _vcmcp_k, _vcmcp_m in list(sys.modules.items()):
    try:
        if _vcmcp_k != __name__ and getattr(_vcmcp_m, '_vcmcp_done', False) is True:
            del sys.modules[_vcmcp_k]
    except Exception:
        pass
_vcmcp_code_file = {CODE}
_vcmcp_result_file = {RESULT}
_vcmcp_out = io.StringIO()
_vcmcp_old = (sys.stdout, sys.stderr)
_vcmcp_res = {'ok': True}
if {USER}:
    _vcmcp_g = getattr(builtins, '_vcmcp_globals', None)
    if _vcmcp_g is None:
        _vcmcp_g = {'__name__': '__vcmcp__'}
        builtins._vcmcp_globals = _vcmcp_g
else:
    # Internal server scripts get a fresh namespace, so they never overwrite the user's variables
    _vcmcp_g = {'__name__': '__vcmcp_internal__'}
# the helpers are set again before every call: a variable of the user's code named 'mat' or 'vec' must not break the
# next call (seen: 'mat' overwritten by a matrix). _vc_vec / _vc_mat are the protected names.
if '_vcmcp_helper_code' not in _vcmcp_g:
    _vcmcp_helper_ns = {}
    exec('''
import vcCore as vc
def _vc_vec(x=0.0, y=0.0, z=0.0):
    # vcVector from x, y, z (mm)
    return vc.vcVector.new(float(x), float(y), float(z))
def _vc_mat(x=0.0, y=0.0, z=0.0, rx=0.0, ry=0.0, rz=0.0):
    # vcMatrix from position (mm) and rotation (degrees, applied Z, Y, X like vc_set_transform)
    m = vc.vcMatrix.new()
    m.translateAbs(float(x), float(y), float(z))
    m.rotateRelZ(float(rz)); m.rotateRelY(float(ry)); m.rotateRelX(float(rx))
    return m
''', _vcmcp_helper_ns)
    _vcmcp_g['_vcmcp_helper_code'] = (_vcmcp_helper_ns['_vc_vec'], _vcmcp_helper_ns['_vc_mat'])
_vcmcp_g['_vc_vec'], _vcmcp_g['_vc_mat'] = _vcmcp_g['_vcmcp_helper_code']
_vcmcp_g['vec'], _vcmcp_g['mat'] = _vcmcp_g['_vcmcp_helper_code']
_vcmcp_g.pop('result', None)
# vc, app and world are set before every call (also after a reset or loading another layout)
import vcCore as _vcmcp_vc
_vcmcp_g['vc'] = _vcmcp_vc
try:
    _vcmcp_g['app'] = _vcmcp_vc.getApplication()
    _vcmcp_g['world'] = _vcmcp_g['app'].WorldManager.ActiveWorld
except Exception:
    pass
import warnings as _vcmcp_warnings
sys.stdout = _vcmcp_out
sys.stderr = _vcmcp_out
try:
    with open(_vcmcp_code_file, encoding='utf-8') as _vcmcp_f:
        _vcmcp_src = _vcmcp_f.read()
    with _vcmcp_warnings.catch_warnings():
        if {SHOW_WARNINGS}:
            _vcmcp_warnings.simplefilter('default')
        else:
            _vcmcp_warnings.simplefilter('ignore', ResourceWarning)
            _vcmcp_warnings.simplefilter('ignore', DeprecationWarning)
        exec(compile(_vcmcp_src, '<mcp>', 'exec'), _vcmcp_g)
    if 'result' in _vcmcp_g:
        _vcmcp_r = _vcmcp_g['result']
        try:
            json.dumps(_vcmcp_r)
            _vcmcp_res['result'] = _vcmcp_r
        except Exception:
            _vcmcp_res['result'] = repr(_vcmcp_r)
except KeyboardInterrupt:
    _vcmcp_res['ok'] = False
    _vcmcp_res['error'] = 'Cancelled: the script was stopped because of a timeout or at the request of the user.\n' + traceback.format_exc()
except BaseException:
    _vcmcp_res['ok'] = False
    _vcmcp_res['error'] = traceback.format_exc()
finally:
    sys.stdout, sys.stderr = _vcmcp_old
_vcmcp_res['output'] = _vcmcp_out.getvalue()
with open(_vcmcp_result_file, 'w', encoding='utf-8') as _vcmcp_f:
    json.dump(_vcmcp_res, _vcmcp_f)
_vcmcp_done = True
";

        // Calls a function of the helper library vcmcp_lib.py. The library is loaded once
        // and reloaded when the file has changed.
        private const string CallScript = @"
import json, builtins, os
_lib_file = {LIB}
_stamp = os.path.getmtime(_lib_file)
_lib = getattr(builtins, '_vcmcp_lib', None)
if _lib is None or _lib.get('__stamp__') != (_lib_file, _stamp):
    _lib = {'__name__': 'vcmcp_lib'}
    with open(_lib_file, encoding='utf-8') as _f:
        exec(compile(_f.read(), 'vcmcp_lib.py', 'exec'), _lib)
    _lib['__stamp__'] = (_lib_file, _stamp)
    builtins._vcmcp_lib = _lib
with open({ARGS}, encoding='utf-8') as _f:
    _args = json.load(_f)
result = _lib[{FUNC}](_args)
";

        private static string PyString(string path)
        {
            return "r'" + path.Replace("'", "\\'") + "'";
        }

        /// <summary>
        /// Runs code. userScope=true: the persistent namespace of vc_run_python (variables survive between
        /// calls); false: a fresh namespace for internal server scripts.
        /// </summary>
        public static JObject Run(string code, bool userScope = false, bool showWarnings = false)
        {
            Directory.CreateDirectory(WorkDir);
            string id = Guid.NewGuid().ToString("N");
            string codeFile = Path.Combine(WorkDir, "code_" + id + ".py");
            string wrapperFile = Path.Combine(WorkDir, "run_" + id + ".py");
            string resultFile = Path.Combine(WorkDir, "result_" + id + ".json");
            try
            {
                var utf8 = new UTF8Encoding(false);
                File.WriteAllText(codeFile, code ?? "", utf8);
                File.WriteAllText(wrapperFile,
                    Wrapper.Replace("{CODE}", PyString(codeFile)).Replace("{RESULT}", PyString(resultFile))
                           .Replace("{USER}", userScope ? "True" : "False")
                           .Replace("{SHOW_WARNINGS}", showWarnings ? "True" : "False"), utf8);

                IApplication app = IoC.Get<IApplication>();
                uiThreadId = GetCurrentThreadId();
                IsRunning = true;
                try
                {
                    app.CommandManager.ExecutePythonFile(wrapperFile, ScriptLanguage.Python3);
                }
                finally
                {
                    IsRunning = false;
                }

                if (!File.Exists(resultFile))
                {
                    return new JObject
                    {
                        ["ok"] = false,
                        ["error"] = "Python returned no result. Python 3 may not be available in Visual Components " +
                                    "or the script was cancelled. See the Output panel in VC.",
                        ["output"] = ""
                    };
                }
                return JObject.Parse(File.ReadAllText(resultFile, Encoding.UTF8));
            }
            finally
            {
                TryDelete(codeFile);
                TryDelete(wrapperFile);
                TryDelete(resultFile);
            }
        }

        /// <summary>
        /// Calls a function from vcmcp_lib.py. Returns its result; throws on a Python error.
        /// </summary>
        public static JToken Call(string function, JObject args)
        {
            Directory.CreateDirectory(WorkDir);
            string argsFile = Path.Combine(WorkDir, "args_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(argsFile, (args ?? new JObject()).ToString(Formatting.None), new UTF8Encoding(false));
                string script = CallScript
                    .Replace("{LIB}", PyString(EnsureLibrary()))
                    .Replace("{ARGS}", PyString(argsFile))
                    .Replace("{FUNC}", "'" + function + "'");
                JObject r = Run(script);
                if (!((bool?)r["ok"] ?? false))
                {
                    string error = ((string)r["error"] ?? "Unknown Python error").TrimEnd();
                    // For expected errors (ValueError from the library) show only the message
                    string[] lines = error.Split('\n');
                    string last = lines[lines.Length - 1].Trim();
                    if (last.StartsWith("ValueError: ")) throw new ArgumentException(last.Substring(12));
                    throw new InvalidOperationException(error);
                }
                return r["result"] ?? JValue.CreateNull();
            }
            finally
            {
                TryDelete(argsFile);
            }
        }

        /// <summary>Extracts the embedded library to the temp folder (once per plugin build).</summary>
        private static string EnsureLibrary()
        {
            if (libFile != null && File.Exists(libFile)) return libFile;
            var asm = typeof(PythonRunner).Assembly;
            string target = Path.Combine(WorkDir, "vcmcp_lib_" + asm.ManifestModule.ModuleVersionId.ToString("N") + ".py");
            if (!File.Exists(target))
            {
                using (Stream s = asm.GetManifestResourceStream("VcMcp.Python.vcmcp_lib.py"))
                {
                    if (s == null) throw new InvalidOperationException("Embedded library vcmcp_lib.py is missing.");
                    using (var f = File.Create(target)) s.CopyTo(f);
                }
            }
            libFile = target;
            return target;
        }

        public static string ReadResourceText(string name)
        {
            using (Stream s = typeof(PythonRunner).Assembly.GetManifestResourceStream(name))
            {
                if (s == null) return null;
                using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
            }
        }

        private static void TryDelete(string file)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch (Exception) { }
        }

        // ---------------------------------------------------------------- Interrupt

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string name);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GilEnsure();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GilRelease(int state);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SetAsyncExc(uint threadId, IntPtr exception);

        /// <summary>
        /// Raises a KeyboardInterrupt in the running Python script. Only takes effect while the script
        /// is executing Python code (not during a blocking VC call). Returns false if nothing is running
        /// or the interrupt is not possible.
        /// </summary>
        public static bool Interrupt()
        {
            if (!IsRunning || uiThreadId == 0) return false;
            try
            {
                IntPtr module = IntPtr.Zero;
                foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                {
                    string n = m.ModuleName.ToLowerInvariant();
                    if (n.StartsWith("python3") && n.Length > "python3.dll".Length && n.EndsWith(".dll"))
                    {
                        module = GetModuleHandle(m.ModuleName);
                        break;
                    }
                }
                if (module == IntPtr.Zero) return false;

                IntPtr pEnsure = GetProcAddress(module, "PyGILState_Ensure");
                IntPtr pRelease = GetProcAddress(module, "PyGILState_Release");
                IntPtr pAsync = GetProcAddress(module, "PyThreadState_SetAsyncExc");
                IntPtr pExc = GetProcAddress(module, "PyExc_KeyboardInterrupt");
                if (pEnsure == IntPtr.Zero || pRelease == IntPtr.Zero || pAsync == IntPtr.Zero || pExc == IntPtr.Zero) return false;

                var ensure = (GilEnsure)Marshal.GetDelegateForFunctionPointer(pEnsure, typeof(GilEnsure));
                var release = (GilRelease)Marshal.GetDelegateForFunctionPointer(pRelease, typeof(GilRelease));
                var setAsync = (SetAsyncExc)Marshal.GetDelegateForFunctionPointer(pAsync, typeof(SetAsyncExc));
                IntPtr keyboardInterrupt = Marshal.ReadIntPtr(pExc);

                int state = ensure();
                int affected;
                try
                {
                    affected = setAsync(uiThreadId, keyboardInterrupt);
                }
                finally
                {
                    release(state);
                }
                return affected == 1;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
