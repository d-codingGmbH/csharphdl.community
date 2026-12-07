using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Tagging;
using Microsoft.VisualStudio.Threading;

namespace Chdl.VisualStudio
{
    internal sealed class CurrentSource : IDisposable
    {
        private readonly IServiceProvider services;
        private IVsInvisibleEditor editor;
        internal CurrentSource(IServiceProvider services) { this.services = services; }
        private static string BufferText(IVsTextLines buffer)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int size, line, column; ErrorHandler.ThrowOnFailure(buffer.GetSize(out size));
            ProjectWire.Need(size >= 0 && size <= 1048576, "The current source buffer exceeds its bound.");
            ErrorHandler.ThrowOnFailure(buffer.GetLastLineIndex(out line, out column)); string text;
            ErrorHandler.ThrowOnFailure(buffer.GetLineText(0, 0, line, column, out text));
            ProjectWire.Need(ProjectWire.Utf8.GetByteCount(text) <= 1048576, "The current source buffer exceeds its byte bound."); return text;
        }
        private static bool Dirty(object data)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var persistent = data as IVsPersistDocData; int dirty;
            return persistent != null && ErrorHandler.Succeeded(persistent.IsDocDataDirty(out dirty)) && dirty != 0;
        }
        internal static string Document(IServiceProvider services, uint cookie, out bool dirty)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); var table = services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable;
            if (table == null) throw new InvalidOperationException("The current editor table is unavailable.");
            uint flags, readers, writers, item; IVsHierarchy hierarchy; IntPtr data; string moniker;
            ErrorHandler.ThrowOnFailure(table.GetDocumentInfo(cookie, out flags, out readers, out writers, out moniker, out hierarchy, out item, out data));
            try { dirty = data != IntPtr.Zero && Dirty(Marshal.GetObjectForIUnknown(data)); return moniker; }
            finally { if (data != IntPtr.Zero) Marshal.Release(data); }
        }
        internal static bool AnyDirty(IServiceProvider services, LocalRegistration registration, ICollection<string> selected)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); var table = services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable;
            if (table == null) throw new InvalidOperationException("The current editor table is unavailable."); IEnumRunningDocuments documents;
            ErrorHandler.ThrowOnFailure(table.GetRunningDocumentsEnum(out documents)); var one = new uint[1]; uint count; int visited = 0;
            while (documents.Next(1, one, out count) == VSConstants.S_OK && count == 1)
            {
                ProjectWire.Need(++visited <= 2048, "The open-document inventory exceeds this profile."); bool dirty; string path = Document(services, one[0], out dirty);
                if (dirty && Relevant(registration, selected, path)) return true;
            }
            // CPS/XML project editors need not expose their unsaved buffer
            // through IVsPersistDocData. The native document's Saved flag is
            // an additional rejection guard for those configuration buffers.
            var dte = services.GetService(typeof(SDTE)) as EnvDTE80.DTE2;
            if (dte == null) throw new InvalidOperationException("The native document inventory is unavailable.");
            visited = 0;
            foreach (EnvDTE.Document document in dte.Documents)
            {
                ProjectWire.Need(++visited <= 2048, "The native document inventory exceeds this profile.");
                if (!document.Saved && Relevant(registration, selected, document.FullName)) return true;
            }
            return false;
        }
        private static bool Relevant(LocalRegistration registration, ICollection<string> selected, string path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return false;
            path = Path.GetFullPath(path);
            if (!path.StartsWith(registration.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || path.StartsWith(registration.WorkRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            return selected != null ? selected.Contains(path) : path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs.txt", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        }
        internal object Select(LocalRegistration registration, ProjectInstance instance, Func<bool> current)
        {
            ThreadHelper.ThrowIfNotOnUIThread(); ProjectWire.Need(current(), "The selected instance is stale.");
            string file = ProjectFiles.InWorkspace(registration.Workspace, instance.Source.Path);
            byte[] bytes = ProjectFiles.Read(file, 1048576); string original = ProjectWire.Utf8.GetString(bytes);
            ProjectWire.Need(ProjectFiles.Hash(file) == instance.Source.Hash && original.Length == instance.Source.Utf16Length, "The selected source bytes have changed.");
            var manager = services.GetService(typeof(SVsInvisibleEditorManager)) as IVsInvisibleEditorManager;
            if (manager == null) throw new InvalidOperationException("The current editor service is unavailable.");
            ErrorHandler.ThrowOnFailure(manager.RegisterInvisibleEditor(file, null, 0, null, out editor));
            var iid = typeof(IVsTextLines).GUID; IntPtr pointer;
            ErrorHandler.ThrowOnFailure(editor.GetDocData(0, ref iid, out pointer)); IVsTextLines invisible;
            try { invisible = (IVsTextLines)Marshal.GetObjectForIUnknown(pointer); } finally { Marshal.Release(pointer); }
            ProjectWire.Need(!Dirty(invisible) && BufferText(invisible) == original && current(), "The current source buffer is dirty or stale.");
            IVsUIHierarchy hierarchy; uint item; IVsWindowFrame existing;
            bool wasOpen = VsShellUtilities.IsDocumentOpen(services, file, VSConstants.LOGVIEWID_Code, out hierarchy, out item, out existing);
            var textManager = services.GetService(typeof(SVsTextManager)) as IVsTextManager; IVsTextView prior = null;
            if (textManager != null) textManager.GetActiveView(1, null, out prior);
            IVsWindowFrame frame = null; IVsTextView view = null; IVsTextLines buffer = null;
            int oldA = 0, oldB = 0, oldC = 0, oldD = 0; bool selected = false;
            try
            {
                VsShellUtilities.OpenDocument(services, file, VSConstants.LOGVIEWID_Code, out hierarchy, out item, out frame, out view);
                ErrorHandler.ThrowOnFailure(view.GetBuffer(out buffer));
                ProjectWire.Need(!Dirty(buffer) && BufferText(buffer) == original && ProjectFiles.Hash(file) == instance.Source.Hash && current(), "Source changed while its editor was being opened.");
                ErrorHandler.ThrowOnFailure(view.GetSelection(out oldA, out oldB, out oldC, out oldD)); int a, b, c, d;
                ErrorHandler.ThrowOnFailure(buffer.GetLineIndexOfPosition(instance.Source.Start, out a, out b));
                ErrorHandler.ThrowOnFailure(buffer.GetLineIndexOfPosition(instance.Source.Start + instance.Source.Length, out c, out d));
                ErrorHandler.ThrowOnFailure(view.SetSelection(a, b, c, d)); selected = true;
                ErrorHandler.ThrowOnFailure(view.CenterLines(a, 1));
                ErrorHandler.ThrowOnFailure(view.GetSelection(out a, out b, out c, out d)); int start, end; string text;
                ErrorHandler.ThrowOnFailure(buffer.GetPositionOfLineIndex(a, b, out start)); ErrorHandler.ThrowOnFailure(buffer.GetPositionOfLineIndex(c, d, out end));
                ErrorHandler.ThrowOnFailure(view.GetSelectedText(out text));
                ProjectWire.Need(start == instance.Source.Start && end - start == instance.Source.Length && text == original.Substring(start, end - start) && current(), "The actual editor selection differs from the source witness.");
                string selectedHash; using (var hash = SHA256.Create()) selectedHash = string.Concat(hash.ComputeHash(ProjectWire.Utf8.GetBytes(text)).Select(v => v.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
                return new { instanceId = instance.Id, instancePath = instance.Path, path = instance.Source.Path, start, length = end - start,
                    selectedTextSha256 = selectedHash, selectedText = text.Length <= 4096 ? text : null };
            }
            catch
            {
                if (selected && wasOpen && view != null) view.SetSelection(oldA, oldB, oldC, oldD);
                if (!wasOpen && frame != null && buffer != null && !Dirty(buffer)) frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
                if (prior != null) prior.SendExplicitFocus(); throw;
            }
        }
        internal static async Task<object> ObserveActiveAsync(IServiceProvider services, LocalRegistration registration, string expectedFile, JoinableTaskFactory factory)
        {
            await factory.SwitchToMainThreadAsync();
            var dte = services.GetService(typeof(SDTE)) as EnvDTE80.DTE2;
            if (dte == null || dte.ActiveDocument == null) throw new InvalidOperationException("There is no active current source document.");
            string file = ProjectFiles.Physical(dte.ActiveDocument.FullName);
            ProjectWire.Need(string.Equals(file, ProjectFiles.Physical(expectedFile), StringComparison.OrdinalIgnoreCase), "Native diagnostic navigation has not activated its target document.");
            ProjectWire.Need(file.StartsWith(registration.Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "The active source is outside the registered workspace.");
            IVsUIHierarchy hierarchy; uint item; IVsWindowFrame frame;
            ProjectWire.Need(VsShellUtilities.IsDocumentOpen(services, file, VSConstants.LOGVIEWID_Code, out hierarchy, out item, out frame), "The native diagnostic editor is unavailable.");
            IVsTextView view = VsShellUtilities.GetTextView(frame);
            ProjectWire.Need(view != null, "The native diagnostic text view is unavailable.");
            IVsTextLines buffer; ErrorHandler.ThrowOnFailure(view.GetBuffer(out buffer));
            string text = BufferText(buffer); ProjectWire.Need(!Dirty(buffer) && text == ProjectWire.Utf8.GetString(ProjectFiles.Read(file, 1048576)), "The active editor is dirty or differs from disk.");
            int a, b, c, d, start, end, line, column; ErrorHandler.ThrowOnFailure(view.GetSelection(out a, out b, out c, out d));
            ErrorHandler.ThrowOnFailure(buffer.GetPositionOfLineIndex(a, b, out start)); ErrorHandler.ThrowOnFailure(buffer.GetPositionOfLineIndex(c, d, out end));
            ErrorHandler.ThrowOnFailure(view.GetCaretPos(out line, out column));
            var components = services.GetService(typeof(SComponentModel)) as IComponentModel;
            if (components == null) throw new InvalidOperationException("The native editor component model is unavailable.");
            var adapters = components.GetService<IVsEditorAdaptersFactoryService>();
            var aggregators = components.GetService<IViewTagAggregatorFactoryService>();
            ProjectWire.Need(adapters != null && aggregators != null, "The native diagnostic tag services are unavailable.");
            var nativeBuffer = adapters.GetDataBuffer((IVsTextBuffer)buffer);
            var nativeView = adapters.GetWpfTextView(view);
            ProjectWire.Need(nativeBuffer != null && nativeView != null, "The native diagnostic buffer/view is unavailable.");
            var snapshot = nativeBuffer.CurrentSnapshot;
            ProjectWire.Need(snapshot.GetText() == text && start >= 0 && start < snapshot.Length, "The native diagnostic snapshot changed.");
            object[] nativeErrors = new object[0];
            using (var tags = aggregators.CreateTagAggregator<IErrorTag>(nativeView))
            {
                for (int attempt = 0; attempt < 25; attempt++)
                {
                    ProjectWire.Need(nativeBuffer.CurrentSnapshot == snapshot && !Dirty(buffer) &&
                        string.Equals(dte.ActiveDocument.FullName, file, StringComparison.OrdinalIgnoreCase) &&
                        BufferText(buffer) == text && ProjectWire.Utf8.GetString(ProjectFiles.Read(file, 1048576)) == text, "The diagnostic source changed while native tags were loading.");
                    nativeErrors = tags.GetTags(new SnapshotSpan(snapshot, start, 1))
                        .SelectMany(tag => tag.Span.GetSpans(snapshot).Select(span => new { span, tag.Tag.ErrorType }))
                        .Where(tag => tag.span.Start.Position <= start && tag.span.End.Position > start)
                        .Select(tag => (object)new { start = tag.span.Start.Position, length = tag.span.Length, errorType = tag.ErrorType }).ToArray();
                    if (nativeErrors.Length != 0) break;
                    await Task.Delay(200); await factory.SwitchToMainThreadAsync();
                }
            }
            return new { path = file.Substring(registration.Workspace.Length + 1).Replace(Path.DirectorySeparatorChar, '/'), hash = ProjectFiles.Hash(file),
                sourceUtf16Length = text.Length, start, length = end - start, caretLine = line, caretColumn = column, nativeErrorSpans = nativeErrors };
        }
        public void Dispose()
        { ThreadHelper.ThrowIfNotOnUIThread(); if (editor != null) { Marshal.ReleaseComObject(editor); editor = null; } }
    }
}
