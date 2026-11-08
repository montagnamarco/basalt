using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace Basalt.Forms.Tests.DataBinding;

public class RelatedBindingManagerTests
{
    private sealed class Parent
    {
        public BindingList<Child>? Children { get; set; }
        public Child? Favorite { get; set; }
    }

    private sealed class NotifyingParent : INotifyPropertyChanged
    {
        private BindingList<Child>? _children;

        public BindingList<Child>? Children
        {
            get => _children;
            set
            {
                _children = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Children)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class NamedEventParent
    {
        private BindingList<Child>? _children;

        public BindingList<Child>? Children
        {
            get => _children;
            set
            {
                _children = value;
                ChildrenChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public event EventHandler? ChildrenChanged;
    }

    private sealed class MixedEventParent : INotifyPropertyChanged
    {
        private BindingList<Child>? _children;
        private string _other = string.Empty;

        public BindingList<Child>? Children
        {
            get => _children;
            set
            {
                _children = value;
                ChildrenChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public string Other
        {
            get => _other;
            set
            {
                _other = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Other)));
            }
        }

        public event EventHandler? ChildrenChanged;
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class Child
    {
        public string Name { get; set; } = string.Empty;
        public BindingList<Leaf> Leaves { get; set; } = new();
    }

    private sealed class Leaf
    {
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public void Detail_manager_follows_parent_and_unsubscribes_from_old_list()
    {
        var first = new BindingList<Child> { new() { Name = "First" } };
        var second = new BindingList<Child> { new() { Name = "Second" } };
        var parents = new BindingList<Parent> { new() { Children = first }, new() { Children = second } };
        var context = new BindingContext();
        var parent = (CurrencyManager)context[parents];
        var detail = (CurrencyManager)context[parents, "Children"];
        var control = new Control { BindingContext = context };
        control.DataBindings.Add("Text", parents, "Children.Name");
        var changes = 0;
        detail.ListChanged += (_, _) => changes++;

        parent.Position = 1;

        Assert.Same(detail, context[parents, "Children"]);
        Assert.Same(second, detail.List);
        Assert.Equal("Second", control.Text);
        var changesAfterNavigation = changes;
        first.Add(new Child { Name = "Old" });
        Assert.Equal(changesAfterNavigation, changes);
        second.Add(new Child { Name = "New" });
        Assert.True(changes > changesAfterNavigation);
    }

    [Fact]
    public void Related_lists_follow_empty_and_null_parents_and_nested_navigation()
    {
        var parents = new BindingList<Parent>();
        var context = new BindingContext();
        var parent = (CurrencyManager)context[parents];
        var children = (CurrencyManager)context[parents, "Children"];
        var leaves = (CurrencyManager)context[parents, "Children.Leaves"];
        Assert.Equal(0, leaves.Count);

        parents.Add(new Parent { Children = null });
        parents.Add(new Parent
        {
            Children = new BindingList<Child>
            {
                new() { Leaves = new BindingList<Leaf> { new() { Name = "Leaf" } } }
            }
        });
        parent.Position = 1;
        Assert.Equal("Leaf", ((Leaf)leaves.Current!).Name);

        parent.Position = 0;
        Assert.Equal(0, children.Count);
        Assert.Equal(0, leaves.Count);
        Assert.Equal(-1, leaves.Position);
    }

    [Fact]
    public void Live_sources_do_not_keep_abandoned_related_managers_alive()
    {
        var children = new BindingList<Child> { new() };
        var parents = new BindingList<Parent> { new() { Children = children } };
        var (parentManager, childManager) = CreateAndForgetManagers(parents);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(parentManager.TryGetTarget(out _));
        Assert.False(childManager.TryGetTarget(out _));
        GC.KeepAlive(parents);
        GC.KeepAlive(children);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<object> Parent, WeakReference<object> Child) CreateAndForgetManagers(
        BindingList<Parent> parents)
    {
        var context = new BindingContext();
        var parent = context[parents];
        var child = context[parents, "Children"];

        return (new WeakReference<object>(parent), new WeakReference<object>(child));
    }

    [Fact]
    public void Related_list_follows_notifying_parent_property_replacement()
    {
        var first = new BindingList<Child> { new() { Name = "First" } };
        var second = new BindingList<Child> { new() { Name = "Second" } };
        var parent = new NotifyingParent { Children = first };
        var context = new BindingContext();
        var manager = (CurrencyManager)context[parent, nameof(NotifyingParent.Children)];

        parent.Children = second;

        Assert.Same(second, manager.List);
        Assert.Equal("Second", ((Child)manager.Current!).Name);
    }

    [Fact]
    public void Related_list_follows_named_property_change_event()
    {
        var first = new BindingList<Child> { new() };
        var second = new BindingList<Child> { new() };
        var parent = new NamedEventParent { Children = first };
        var context = new BindingContext();
        var manager = (CurrencyManager)context[parent, nameof(NamedEventParent.Children)];

        parent.Children = second;

        Assert.Same(second, manager.List);
    }

    [Fact]
    public void Related_list_follows_named_event_when_parent_also_implements_property_changed()
    {
        var first = new BindingList<Child> { new() };
        var second = new BindingList<Child> { new() };
        var parent = new MixedEventParent { Children = first };
        var context = new BindingContext();
        var manager = (CurrencyManager)context[parent, nameof(MixedEventParent.Children)];

        parent.Children = second;

        Assert.Same(second, manager.List);
    }

    [Fact]
    public void Live_child_list_does_not_keep_notifying_parent_or_managers_alive()
    {
        var children = new BindingList<Child> { new() };
        var descriptor = TypeDescriptor.GetProperties(typeof(NotifyingParent))[nameof(NotifyingParent.Children)]!;
        Assert.True(descriptor.SupportsChangeEvents);
        var references = CreateAndForgetNotifyingParent(children);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.All(references, reference => Assert.False(reference.TryGetTarget(out _)));
        GC.KeepAlive(children);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<object>[] CreateAndForgetNotifyingParent(BindingList<Child> children)
    {
        var parent = new NotifyingParent { Children = children };
        var parents = new BindingList<NotifyingParent> { parent };
        var context = new BindingContext();
        var parentManager = context[parents];
        var childManager = context[parents, nameof(NotifyingParent.Children)];

        return
        [
            new WeakReference<object>(parent),
            new WeakReference<object>(parents),
            new WeakReference<object>(context),
            new WeakReference<object>(parentManager),
            new WeakReference<object>(childManager)
        ];
    }

    [Fact]
    public void Related_object_manager_follows_parent_including_null()
    {
        var favorite = new Child { Name = "Favorite" };
        var parents = new BindingList<Parent> { new(), new() { Favorite = favorite } };
        var context = new BindingContext();
        var parent = (CurrencyManager)context[parents];
        var related = context[parents, "Favorite"];
        Assert.Null(related.Current);

        parent.Position = 1;
        Assert.Same(favorite, related.Current);
        parent.Position = 0;
        Assert.Null(related.Current);
    }
}
