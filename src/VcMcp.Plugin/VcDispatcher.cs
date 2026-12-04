// MCP by Inasoft - MCP server for Visual Components
// Copyright (C) 2026 Inasoft Systems GmbH
// SPDX-License-Identifier: AGPL-3.0-only
// Additional terms under AGPL section 7: see LICENSE-ADDITIONAL-TERMS.md

using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Caliburn.Micro;
using VisualComponents.Create3D;

namespace VcMcp
{
    /// <summary>
    /// Runs code on the Visual Components UI thread. The VC API is not thread-safe,
    /// so all access from the HTTP server goes through this class.
    /// </summary>
    public static class VcDispatcher
    {
        public static Dispatcher Dispatcher { get; set; }

        /// <summary>Set by the cancel button; tools with a wait loop check it.</summary>
        public static volatile bool CancelRequested;

        /// <summary>
        /// IApplication.ProgressContext, fetched on the UI thread (see CancelBlockingCall).
        /// </summary>
        private static IProgressContext progressContext;

        private static Dispatcher GetDispatcher()
        {
            Dispatcher d = Dispatcher ?? (System.Windows.Application.Current != null ? System.Windows.Application.Current.Dispatcher : null);
            if (d == null) throw new InvalidOperationException("Visual Components UI thread not available.");
            return d;
        }

        public static T Invoke<T>(Func<T> func, int timeoutSeconds)
        {
            Dispatcher d = GetDispatcher();
            if (d.CheckAccess())
            {
                CaptureProgressContext();
                return func();
            }

            DispatcherOperation<T> op = d.InvokeAsync(() =>
            {
                CaptureProgressContext();
                return func();
            }, DispatcherPriority.Normal);
            DispatcherOperationStatus status = op.Wait(TimeSpan.FromSeconds(timeoutSeconds));
            if (status == DispatcherOperationStatus.Completed) return op.Result;

            if (status == DispatcherOperationStatus.Pending && op.Abort())
                throw new TimeoutException("Visual Components was busy for " + timeoutSeconds +
                    " s (e.g. an open dialog); the call was not executed.");

            // The call is still running: interrupt a Python script and cancel a cancellable VC operation,
            // then wait briefly for the call to end.
            if (CancelBlockingCall())
            {
                if (op.Wait(TimeSpan.FromSeconds(10)) == DispatcherOperationStatus.Completed) return op.Result;
            }

            throw new TimeoutException("The call is still running in Visual Components after " + timeoutSeconds +
                " s and could not be cancelled. The result is unknown.");
        }

        /// <summary>
        /// Queues an action on the UI thread without waiting for it. For event handlers that may run on the
        /// simulation thread and must not block it. Exceptions of the action are swallowed.
        /// </summary>
        public static void Post(System.Action action)
        {
            Dispatcher d = GetDispatcher();
            d.BeginInvoke(new System.Action(() =>
            {
                try { action(); } catch (Exception) { }
            }), DispatcherPriority.Normal);
        }

        /// <summary>
        /// Tries to end a call that blocks the UI thread. Runs on any thread (the UI thread is busy).
        /// 1. Raises a KeyboardInterrupt in a running Python script (takes effect only while Python code executes).
        /// 2. Calls IProgressContext.Cancel() if the operation that currently reports progress through
        ///    IApplication.ProgressContext supports it (CanCancel), e.g. a long load or import. VC itself calls
        ///    Cancel() from a background thread (BusyScope progress dialog), so calling it from here matches its use.
        /// Returns true if at least one of the two was possible.
        /// </summary>
        public static bool CancelBlockingCall()
        {
            bool done = PythonRunner.Interrupt();
            IProgressContext context = progressContext;
            if (context != null)
            {
                try
                {
                    if (context.CanCancel)
                    {
                        context.Cancel();
                        done = true;
                    }
                }
                catch (Exception)
                {
                }
            }
            return done;
        }

        private static void CaptureProgressContext()
        {
            if (progressContext != null) return;
            try
            {
                progressContext = IoC.Get<IApplication>().ProgressContext;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>Waits without blocking the UI thread. Throws if the user cancels.</summary>
        public static void Sleep(int milliseconds)
        {
            Thread.Sleep(milliseconds);
            if (CancelRequested) throw new OperationCanceledException("Cancelled by the user.");
        }
    }
}
