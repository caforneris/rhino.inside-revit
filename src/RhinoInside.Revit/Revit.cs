using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using ARAS = Autodesk.Revit.ApplicationServices;
using ARDB = Autodesk.Revit.DB;
using ARUI = Autodesk.Revit.UI;

namespace RhinoInside.Revit
{
  /// <summary>
  /// Provides a set of static (Shared in Visual Basic) methods for accessing Revit API from Rhino.Inside.
  /// </summary>
  public static partial class Revit
  {
    internal static ARUI.Result OnStartup()
    {
      if (MainWindow.IsZero)
      {
        var result = Core.CheckSetup();
        if (result != ARUI.Result.Succeeded)
          return result;

        // Refuse, rather than crash, when Revit's own opennurbs.dll already owns the name.
        //
        // With isolation disabled there is exactly one opennurbs.dll per process. If Revit's
        // 3DM importer loaded Autodesk's build first, constructing RhinoCore binds Rhino's
        // native startup to it and Revit dies with an access violation in coreclr at
        // "Creating RhinoCore..." - no managed exception, no chance to report. That is what
        // every crash dump on this deployment showed. The only recovery is a restart with
        // Rhino starting first, so say so here instead of taking the session down.
        if (IsForeignOpenNurbsLoaded(out string foreignPath))
        {
          Core.Host.Services.WriteJournalComment($"[RIR-DEBUG] Refusing to start RhinoCore: foreign opennurbs.dll already loaded from '{foreignPath}'", timeStamp: true);

          using
          (
            var taskDialog = new ARUI.TaskDialog("Rhino.Inside")
            {
              Id = $"{typeof(Revit).FullName}.OnStartup.ForeignOpenNurbs",
              MainIcon = External.UI.TaskDialogIcons.IconError,
              TitleAutoPrefix = true,
              AllowCancellation = true,
              MainInstruction = "Rhino.Inside cannot start in this Revit session",
              MainContent = "Revit's 3DM importer has already loaded its own copy of opennurbs.dll, " +
                            "and Rhino ships a library with the same name. Starting Rhino now would crash Revit.",
              ExpandedContent = $"Loaded from:\n{foreignPath}\n\n" +
                                "This happens when a model that contains a Rhino import is shown or queried " +
                                "before Rhino.Inside starts.",
              FooterText = "Restart Revit and let Rhino.Inside start before opening the model."
            }
          )
          {
            taskDialog.Show();
          }

          return ARUI.Result.Cancelled;
        }

        MainWindow = (WindowHandle) Core.Host.MainWindowHandle;

        try   { result = Rhinoceros.Startup(); }
        catch { result = ARUI.Result.Failed; }

        if (result != ARUI.Result.Succeeded)
        {
          MainWindow = WindowHandle.Zero;
          return result;
        }

        // Register some events
        Core.Host.Idling += OnIdle;
        Core.Host.Services.DocumentChanged += OnDocumentChanged;

        Core.CurrentStatus = Core.Status.Ready;
      }

      return ARUI.Result.Succeeded;
    }

    /// <summary>
    /// Whether a module named opennurbs.dll is resident that is not Rhino's own.
    /// </summary>
    /// <remarks>
    /// Rhino's copy lives under the Rhino system folder reported by the installed
    /// distribution. Anything else - in practice Revit's own opennurbs.dll beside Revit.exe,
    /// loaded by its 3DM importer - is foreign, and RhinoCore cannot be started on top of it.
    /// </remarks>
    internal static bool IsForeignOpenNurbsLoaded(out string path)
    {
      path = default;

      var module = LibraryHandle.GetLoadedModule("opennurbs.dll");
      if (module == LibraryHandle.Zero)
        return false;

      path = module.ModuleFileName;
      if (string.IsNullOrEmpty(path))
        return false;

      var rhinoSystem = Core.Distribution?.Path;
      if (!string.IsNullOrEmpty(rhinoSystem))
      {
        var rhinoSystemFull = System.IO.Path.GetFullPath(rhinoSystem).TrimEnd('\\') + '\\';
        if (System.IO.Path.GetFullPath(path).StartsWith(rhinoSystemFull, StringComparison.OrdinalIgnoreCase))
          return false;
      }

      return true;
    }

    internal static ARUI.Result Shutdown()
    {
      using (Diagnostics.ShutdownTrace.Scope("Revit.Shutdown"))
      {
        if (MainWindow.IsZero)
        {
          Diagnostics.ShutdownTrace.Write("Revit.Shutdown", "MainWindow is zero - Rhino was never started, nothing to tear down");
          return ARUI.Result.Succeeded;
        }

        var rhinoResult = Rhinoceros.Shutdown();
        Diagnostics.ShutdownTrace.Write("Rhinoceros.Shutdown", $"returned {rhinoResult}");

        // Unregister some events. Guarded individually so a failure here cannot strand the
        // steps after it - see the note on ShutdownTrace.Try.
        Diagnostics.ShutdownTrace.Try("Revit.DocumentChanged -= OnDocumentChanged", () => Core.Host.Services.DocumentChanged -= OnDocumentChanged);
        Diagnostics.ShutdownTrace.Try("Revit.Idling -= OnIdle", () => Core.Host.Idling -= OnIdle);
        Diagnostics.ShutdownTrace.Try("MainWindow.SetHandleAsInvalid", () => MainWindow.SetHandleAsInvalid());

        // Reported to Revit as success regardless, as before: a teardown problem is ours to
        // read in the trace, not a modal dialog in the user's face on the way out.
        return ARUI.Result.Succeeded;
      }
    }

    static bool isRefreshActiveViewPending = false;
    internal static void RefreshActiveView() => isRefreshActiveViewPending = true;

    static void OnIdle(object sender, ARUI.Events.IdlingEventArgs args)
    {
      if (Core.CurrentStatus > Core.Status.Available)
      {
        if (ProcessIdleActions())
          args.SetRaiseWithoutDelay();
      }
    }

    internal static event EventHandler<ARDB.Events.DocumentChangedEventArgs> DocumentChanged;
    private static void OnDocumentChanged(object sender, ARDB.Events.DocumentChangedEventArgs args)
    {
      var document = args.GetDocument();
      if (document.Equals(ActiveDBDocument))
        CancelReadActions();

      DocumentChanged?.SafeInvoke(sender, args);
    }

    #region Idling Actions
    private static readonly Queue<Action> idlingActions = new Queue<Action>();
    internal static void EnqueueIdlingAction(Action action)
    {
      lock (idlingActions)
        idlingActions.Enqueue(action);
    }

    internal static bool ProcessIdleActions()
    {
      bool pendingIdleActions = false;

      // Document dependant tasks need a document
      if (ActiveDBDocument != null)
      {
        // 1. Do all document read actions
        if (ProcessReadActions())
          pendingIdleActions = true;

        // 2. Refresh Active View if necesary
        bool regenComplete = DirectContext3DServer.RegenComplete();
        if (isRefreshActiveViewPending || !regenComplete)
        {
          isRefreshActiveViewPending = false;

          var RefreshTime = new Stopwatch();
          RefreshTime.Start();

          if (ActiveUIDocument?.ActiveGraphicalView is ARDB.View activeGraphicalView && DirectContext3DServer.IsAvailable(activeGraphicalView))
            ActiveUIDocument.RefreshActiveView();

          RefreshTime.Stop();
          DirectContext3DServer.RegenThreshold = Math.Max(RefreshTime.ElapsedMilliseconds / 3, 100);
        }

        if (!regenComplete)
          pendingIdleActions = true;
      }

      // Non document dependant tasks
      lock (idlingActions)
      {
        while (idlingActions.Count > 0)
          idlingActions.Dequeue().SafeInvoke();
      }

      return pendingIdleActions;
    }

    static readonly Queue<Action<ARDB.Document, bool>> docReadActions = new Queue<Action<ARDB.Document, bool>>();
    internal static void EnqueueReadAction(Action<ARDB.Document, bool> action)
    {
      lock (docReadActions)
        docReadActions.Enqueue(action);
    }

    static void CancelReadActions() => ProcessReadActions(true);
    static bool ProcessReadActions(bool cancel = false)
    {
      lock (docReadActions)
      {
        if (docReadActions.Count > 0)
        {
          var stopWatch = new Stopwatch();

          while (docReadActions.Count > 0)
          {
            // We will do as much work as possible in 150 ms on each OnIdle event
            if (!cancel && stopWatch.ElapsedMilliseconds > 150)
              return true; // there is pending work to do

            stopWatch.Start();
            docReadActions.Dequeue().SafeInvoke(ActiveDBDocument, cancel);
            stopWatch.Stop();
          }
        }
      }

      // there is no more work to do
      return false;
    }
    #endregion

    #region Public Properties
    internal static WindowHandle MainWindow { get; private set; } = WindowHandle.Zero;
    static ARUI.UIApplication HostApplication => Core.Host.Value as ARUI.UIApplication;

    /// <summary>
    /// Gets the active <see cref="ARUI.UIApplication"/> in the current UI session.
    /// </summary>
    /// <remarks>
    /// Provides access to windows, documents, events used at UI level.
    /// </remarks>
    /// <since>1.0</since>
    public static ARUI.UIApplication ActiveUIApplication => new ARUI.UIApplication(HostApplication.Application);

    /// <summary>
    /// Gets the active <see cref="ARAS.Application"/> in the current DB session.
    /// </summary>
    /// <remarks>
    /// Provides access to tolerances, documents, events used at databse level.
    /// </remarks>
    /// <since>1.0</since>
    public static ARAS.Application ActiveDBApplication => HostApplication.Application;

    /// <summary>
    /// Gets the active <see cref="ARUI.UIDocument"/> in the Revit UI.
    /// </summary>
    /// <since>1.0</since>
    public static ARUI.UIDocument ActiveUIDocument => HostApplication.ActiveUIDocument;

    /// <summary>
    /// Gets the active <see cref="ARDB.Document"/> in the Revit UI.
    /// </summary>
    /// <since>1.0</since>
    public static ARDB.Document ActiveDBDocument => ActiveUIDocument?.Document;

    internal static double ModelUnits => Convert.Geometry.UnitConverter.ToModelLength; // 1 feet in Rhino model units
    #endregion
  }
}
