using Dalamud.Bindings.ImGui;

namespace MappingTheRealm.Navigation.Debug;

public sealed class InspectorTree
{
    private uint selection;

    public readonly record struct Interaction(bool Selected, bool Hovered)
    {
        public bool Highlighted => Selected || Hovered;
    }

    public ref struct Branch
    {
        private bool ownsId;
        public readonly bool Opened { get; }
        public readonly Interaction State { get; }
        public readonly bool Selected => State.Selected;
        public readonly bool Hovered => State.Hovered;
        public readonly bool Highlighted => State.Highlighted;

        internal Branch(bool opened, Interaction state)
        {
            Opened = opened;
            State = state;
            ownsId = true;
        }

        public void Dispose()
        {
            if (!ownsId)
                return;
            ownsId = false;
            if (Opened)
                ImGui.TreePop();
            ImGui.PopID();
        }
    }

    public Interaction Item(string label, uint color = uint.MaxValue)
    {
        using var entry = Node(label, true, color);
        return entry.State;
    }

    public Branch Node(string label, bool leaf = false, uint color = uint.MaxValue)
    {
        uint key = ImGui.GetID(label);
        var flags = selection == key ? ImGuiTreeNodeFlags.Selected : ImGuiTreeNodeFlags.None;
        if (leaf)
            flags |= ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen;

        ImGui.PushID((int)key);
        bool expanded = false;
        try
        {
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            try
            {
                expanded = ImGui.TreeNodeEx(label, flags) && !leaf;
            }
            finally
            {
                ImGui.PopStyleColor();
            }
            return new(expanded, Observe(key, label));
        }
        catch
        {
            new Branch(expanded, default).Dispose();
            throw;
        }
    }

    private Interaction Observe(uint key, string label)
    {
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            selection = key;
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            ImGui.SetClipboardText(label);
        return new(selection == key, ImGui.IsItemHovered());
    }
}
