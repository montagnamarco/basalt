using System.Collections;
using System.ComponentModel;

namespace System.Windows.Forms;

internal sealed class RelatedCurrencyManager : CurrencyManager
{
    private readonly RelatedBindingTracker _tracker;

    internal RelatedCurrencyManager(BindingManagerBase parent, PropertyDescriptor property)
        : base(GetList(parent.Current, property))
    {
        _tracker = new RelatedBindingTracker(parent, property, this, static (manager, value) =>
            ((RelatedCurrencyManager)manager).UpdateSource(value));
    }

    private void UpdateSource(object? value)
    {
        SetDataSource(value ?? CreateEmptyList(_tracker.Property.PropertyType));
    }

    private static object GetList(object? current, PropertyDescriptor property)
    {
        return current is null ? CreateEmptyList(property.PropertyType) :
            property.GetValue(current) ?? CreateEmptyList(property.PropertyType);
    }

    private static IList CreateEmptyList(Type listType)
    {
        var elementType = listType.IsArray ? listType.GetElementType() : null;
        var candidates = listType.GetInterfaces().Append(listType);
        foreach (var candidate in candidates)
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IList<>))
            {
                elementType = candidate.GetGenericArguments()[0];
                break;
            }
        }

        return Array.CreateInstance(elementType ?? typeof(object), 0);
    }
}

internal sealed class RelatedPropertyManager : PropertyManager
{
    private readonly RelatedBindingTracker _tracker;

    internal RelatedPropertyManager(BindingManagerBase parent, PropertyDescriptor property)
    {
        SetDataSource(parent.Current is null ? null : property.GetValue(parent.Current));
        _tracker = new RelatedBindingTracker(parent, property, this, static (manager, value) =>
            ((RelatedPropertyManager)manager).SetDataSource(value));
    }

    public override PropertyDescriptorCollection GetItemProperties()
    {
        return Current is null ? TypeDescriptor.GetProperties(_tracker.Property.PropertyType) : base.GetItemProperties();
    }
}

internal sealed class RelatedBindingTracker
{
    private readonly BindingManagerBase _parent;
    private readonly WeakReference<BindingManagerBase> _manager;
    private readonly Action<BindingManagerBase, object?> _updateSource;
    private readonly WeakTrackerSubscription _subscription;
    private object? _currentParent;
    private object? _currentValue;

    internal RelatedBindingTracker(
        BindingManagerBase parent, PropertyDescriptor property, BindingManagerBase manager,
        Action<BindingManagerBase, object?> updateSource)
    {
        _parent = parent;
        _manager = new WeakReference<BindingManagerBase>(manager);
        Property = property;
        _updateSource = updateSource;
        _subscription = new WeakTrackerSubscription(this, parent, property);
        _currentParent = parent.Current;
        _currentValue = _currentParent is null ? null : Property.GetValue(_currentParent);
        _subscription.SetCurrentParent(_currentParent);
        _parent.CurrentChanged += _subscription.OnParentChanged;
        _parent.CurrentItemChanged += _subscription.OnParentChanged;
    }

    internal PropertyDescriptor Property { get; }

    private void OnParentChanged()
    {
        if (!_manager.TryGetTarget(out _))
        {
            Detach();
            return;
        }

        var currentParent = _parent.Current;
        if (!ReferenceEquals(_currentParent, currentParent))
        {
            _currentParent = currentParent;
            _subscription.SetCurrentParent(_currentParent);
        }

        UpdateSource();
    }

    private void Detach()
    {
        _subscription.Detach();
        _currentParent = null;
        _currentValue = null;
    }

    private sealed class WeakTrackerSubscription
    {
        private readonly WeakReference<RelatedBindingTracker> _tracker;
        private readonly WeakReference<BindingManagerBase> _parent;
        private readonly PropertyDescriptor _property;
        private WeakReference<object>? _currentParent;
        private EventDescriptor? _propertyChangedEvent;

        internal WeakTrackerSubscription(RelatedBindingTracker tracker, BindingManagerBase parent, PropertyDescriptor property)
        {
            _tracker = new WeakReference<RelatedBindingTracker>(tracker);
            _parent = new WeakReference<BindingManagerBase>(parent);
            _property = property;
        }

        internal void SetCurrentParent(object? currentParent)
        {
            if (_currentParent is not null && _currentParent.TryGetTarget(out var previousParent))
            {
                if (previousParent is INotifyPropertyChanged notifyingParent)
                    notifyingParent.PropertyChanged -= OnNotifyPropertyChanged;

                _propertyChangedEvent?.RemoveEventHandler(previousParent, new EventHandler(OnPropertyChanged));
            }

            _currentParent = currentParent is null ? null : new WeakReference<object>(currentParent);
            _propertyChangedEvent = null;
            if (currentParent is INotifyPropertyChanged notifyingCurrentParent)
            {
                notifyingCurrentParent.PropertyChanged += OnNotifyPropertyChanged;
            }

            if (currentParent is null) return;

            var changedEvent = TypeDescriptor.GetEvents(currentParent).Find($"{_property.Name}Changed", true);
            if (changedEvent?.EventType != typeof(EventHandler)) return;

            _propertyChangedEvent = changedEvent;
            changedEvent.AddEventHandler(currentParent, new EventHandler(OnPropertyChanged));
        }

        private void OnNotifyPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.PropertyName) &&
                !string.Equals(e.PropertyName, _property.Name, StringComparison.OrdinalIgnoreCase)) return;

            OnPropertyChanged(sender, e);
        }

        internal void OnParentChanged(object? sender, EventArgs e)
        {
            if (_tracker.TryGetTarget(out var tracker)) tracker.OnParentChanged();
            else Detach();
        }

        private void OnPropertyChanged(object? sender, EventArgs e)
        {
            if (_tracker.TryGetTarget(out var tracker)) tracker.UpdateSource();
            else Detach();
        }

        internal void Detach()
        {
            if (_parent.TryGetTarget(out var parent))
            {
                parent.CurrentChanged -= OnParentChanged;
                parent.CurrentItemChanged -= OnParentChanged;
            }

            SetCurrentParent(null);
        }
    }

    private void UpdateSource()
    {
        var value = _currentParent is null ? null : Property.GetValue(_currentParent);
        if (ReferenceEquals(_currentValue, value)) return;

        if (!_manager.TryGetTarget(out var manager))
        {
            Detach();
            return;
        }

        _currentValue = value;
        _updateSource(manager, value);
    }
}
