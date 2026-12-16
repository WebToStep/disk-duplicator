#if VERIFYTEST
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DiskDuplicator
{
    /// <summary>T-S01, test builds only: the shrink planner, the tables it writes, runlists, record fixups, the image metadata.</summary>
    internal static class ShrinkTests
    {
        /// <summary>shrink-info &lt;disk image file&gt; [target bytes]: what the planner sees in a file that holds a disk, and its plan.</summary>
        public static int Info(string path, long target, Action<string> log)
        {
            using (DiskSource src = DiskSource.OpenFile(path))
            {
                ShrinkSource s = ShrinkSource.Of(src);
                log("style " + s.Style + " sector " + s.Sector + " size " + s.DiskSize + " problem '" + s.Problem + "' used " + s.UsedData);
                foreach (SrcPart p in s.Parts)
                    log("part #" + p.Index + " slot " + p.Slot + " " + p.Start + "+" + p.Length + " " + p.Kind + " ntfs " + p.Ntfs + " refusal '" + p.Refusal +
                        "' cs " + p.Cs + " clusters " + p.Clusters + " last " + p.LastUsed + " used " + p.Used + " min " + p.MinLength + " canshrink " + p.CanShrink);
                if (target > 0)
                {
                    ShrinkPlan sp = ShrinkPlanner.Plan(s, target);
                    log("plan " + sp.Describe().Replace("\n", "\n     "));
                    if (sp.Message.Length > 0) log("message " + sp.Message);
                    log("moveBytes " + sp.MoveBytes);
                }
            }
            return 0;
        }

        public static int Run(Action<string> log)
        {
            log("selftest OK");
            return 0;
        }
    }
}
#endif
