using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiskDuplicator
{
    // T-S02: the "Shrink C: by N" button under the size line of the clone screen (the planner's "move" refusal).
    internal sealed partial class MainUi
    {
        TextBlock txtShrink;
        Button btnShrink;
        bool shrinking;             // Windows is resizing a volume: no job, no navigation, the window stays open
        Action confirmAction;       // what the OK button of the overlay does when it is not the start of a job
        Action shrinkOffer;         // opens the confirmation of the button on screen
        int shrinkRequest;
        string shrinkNote = "", shrinkNoteKey = "";     // the result of the last shrink, kept while the same disks are chosen

        void InitShrink()
        {
            txtShrink = Get<TextBlock>("TxtShrink");
            btnShrink = Get<Button>("BtnShrink");
            btnShrink.Click += delegate { if (shrinkOffer != null) shrinkOffer(); };
        }

        void HideShrink()
        {
            if (shrinking) return;
            shrinkRequest++;
            shrinkOffer = null;
            txtShrink.Visibility = Visibility.Collapsed;
            btnShrink.Visibility = Visibility.Collapsed;
        }

        void ShrinkText(string key, string status)
        {
            string note = key == shrinkNoteKey ? shrinkNote : "";
            txtShrink.Text = note.Length > 0 && status.Length > 0 ? note + "\r\n" + status : note + status;
            txtShrink.Visibility = Vis(txtShrink.Text.Length > 0);
        }

        /// <summary>After the size line: asks Windows (off the UI thread) how far the volume can shrink, then shows the button or why not.</summary>
        void OfferShrink(ShrinkPlan p, string key)
        {
            int request = ++shrinkRequest;
            shrinkOffer = null;
            btnShrink.Visibility = Visibility.Collapsed;
            DiskInfo src = listSrc.SelectedItem as DiskInfo, dst = listDst.SelectedItem as DiskInfo;
            if (mode != JobMode.Clone || p == null || p.Case != "move" || p.MoveVolume == null || src == null || dst == null) { ShrinkText(key, ""); return; }
            SrcPart part = p.MoveVolume;
            long needed = p.MoveBytes;
            if (Program.Demo)
            {
                // sample answer of Windows for documentation screenshots: nothing is asked and nothing is resized
                long free = Program.DemoFit == "shrinkcant" ? needed / 3 : needed + (20L << 30);
                ShowShrinkOffer(VolumeShrink.Decide(part.Length, part.Length - free, part.Length, needed), src, dst, part, key);
                if (Program.DemoFit == "shrinkconfirm" && shrinkOffer != null) shrinkOffer();
                return;
            }
            ShrinkText(key, L.F("shrinkbtn.asking", part.Short));
            Task.Factory.StartNew<ShrinkDecision>(delegate { return VolumeShrink.Query(src.Number, part.Start, part.Length, needed); })
                .ContinueWith(delegate(Task<ShrinkDecision> t)
                {
                    Exception err = t.Exception != null ? t.Exception.GetBaseException() : null;
                    Window.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (request != shrinkRequest) return;
                        if (err != null) ShrinkText(key, L.F("shrinkbtn.queryfail", part.Short, err.Message));
                        else ShowShrinkOffer(t.Result, src, dst, part, key);
                    }));
                });
        }

        void ShowShrinkOffer(ShrinkDecision d, DiskInfo src, DiskInfo dst, SrcPart part, string key)
        {
            if (!d.Can) { ShrinkText(key, L.F("shrinkbtn.cannot", part.Short, Fmt.Size(d.CanFree), Fmt.Size(d.Needed))); return; }
            ShrinkText(key, "");
            btnShrink.Content = L.F("shrinkbtn.button", part.Short, Fmt.Size(d.By));
            btnShrink.Visibility = Visibility.Visible;
            shrinkOffer = delegate
            {
                if (running || updating || startWait || shrinking || usbRunning || overlay.Visibility == Visibility.Visible || resumeOverlay.Visibility == Visibility.Visible) return;
                txtError.Visibility = Visibility.Collapsed;
                pending = null;
                confirmAction = delegate { RunShrink(d, src, dst, part, key); };
                txtConfirmTitle.Text = L.F("shrinkbtn.title", part.Short);
                txtConfirmBody.Text = L.F("shrinkbtn.body", src.Title + "  ·  " + Fmt.Size(src.Size), part.Short, Fmt.Size(part.Length), Fmt.Size(d.NewSize), Fmt.Size(d.By));
                chkConfirm.Visibility = Visibility.Collapsed;
                btnConfirmOk.Content = L.F("shrinkbtn.ok", part.Short);
                btnConfirmOk.Background = (Brush)Window.FindResource("Accent");
                btnConfirmOk.IsEnabled = true;
                overlay.Visibility = Visibility.Visible;
            };
        }

        void ShrinkBusy(bool on)
        {
            shrinking = on;
            SetNavEnabled(!on);
            btnStart.IsEnabled = !on;
            btnRefresh.IsEnabled = !on;
            btnUpdate.IsEnabled = !on;
            listSrc.IsEnabled = !on;
            listDst.IsEnabled = !on;
            SetTaskbar(on ? System.Windows.Shell.TaskbarItemProgressState.Indeterminate : System.Windows.Shell.TaskbarItemProgressState.None, 0);
        }

        void RunShrink(ShrinkDecision d, DiskInfo src, DiskInfo dst, SrcPart part, string key)
        {
            if (running || updating || startWait || shrinking || usbRunning || Program.Demo) return;
            ShrinkBusy(true);
            shrinkRequest++;
            shrinkOffer = null;
            btnShrink.Visibility = Visibility.Collapsed;
            shrinkNote = ""; shrinkNoteKey = "";
            ShrinkText(key, L.F("shrinkbtn.working", part.Short));
            KeepAwake keep = new KeepAwake();
            DiagLog.OpenOperation("shrink", true);      // not next to the program: it may be on the volume being resized
            Task.Factory.StartNew<long>(delegate { return VolumeShrink.Execute(src, dst, dst.Size, part.Start, part.Length, d.NewSize); },
                System.Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                .ContinueWith(delegate(Task<long> t)
                {
                    Exception err = t.Exception != null ? t.Exception.GetBaseException() : null;
                    Window.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        keep.Dispose();
                        DiagLog.Close();
                        ShrinkBusy(false);
                        shrinkNote = err == null ? L.F("shrinkbtn.done", part.Short, Fmt.Size(part.Length), Fmt.Size(t.Result))
                                                 : L.F("shrinkbtn.failed", part.Short, err.Message);
                        shrinkNoteKey = key;
                        RefreshDisks();     // rescan; the size line is computed again, the copy is not started
                        UpdateFit();
                    }));
                });
        }
    }
}
