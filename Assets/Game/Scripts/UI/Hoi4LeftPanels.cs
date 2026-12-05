namespace Hoi4.UI
{
    /// <summary>
    /// GAME: the screens that share the left side under the top bar (politics, decisions, research with its tech tree,
    /// production, construction, deployment, officer corps), and the focus tree that opens over them. A plain map click (one no screen took for itself: placing a building, picking a deploy
    /// location) closes them all, then opens the state view (left click) or diplomacy (right click), like HOI4.
    /// Opening one closes the others (each calls CloseAll before it opens), and selecting divisions closes them all
    /// (Watch): one list here, so a new screen added to it is closed everywhere.
    /// </summary>
    public static class Hoi4LeftPanels
    {
        /// <summary>Close the screens whenever divisions get selected (Hoi4UnitSelection calls this once).</summary>
        public static void Watch(Hoi4.Units.Hoi4UnitSelection selection) =>
            selection.Changed += () => { if (selection.Selected.Count > 0) CloseAll(); };

        public static void CloseAll()
        {
            if (Hoi4ResearchPanel.IsOpen) Hoi4ResearchPanel.Instance.Close();      // and its tech tree
            if (Hoi4ProductionPanel.IsOpen) Hoi4ProductionPanel.Instance.Toggle();
            if (Hoi4ConstructionPanel.IsOpen) Hoi4ConstructionPanel.Instance.Close();
            if (Hoi4DeploymentPanel.IsOpen) Hoi4DeploymentPanel.Instance.Close();
            if (Hoi4PoliticsPanel.IsOpen) Hoi4PoliticsPanel.Instance.Close();
            if (Hoi4DecisionPanel.IsOpen) Hoi4DecisionPanel.Instance.Close();
            if (Hoi4OfficerCorpsPanel.IsOpen) Hoi4OfficerCorpsPanel.Instance.Close();
            if (Hoi4DoctrinePanel.IsOpen) Hoi4DoctrinePanel.Instance.Close();     // the doctrine view takes its place
            if (Hoi4FocusPanel.IsOpen) Hoi4FocusPanel.Instance.Close();           // the focus tree lies over them
        }
    }
}
