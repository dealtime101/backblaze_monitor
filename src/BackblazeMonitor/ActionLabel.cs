namespace BackblazeMonitor;

/// <summary>
/// A label that acts like a button for the keyboard and for assistive technology: it takes the focus (Tab),
/// shows a focus rectangle, and Enter or Space activates it, like a click. A plain Label can do none of this.
/// </summary>
internal sealed class ActionLabel : Label
{
    public ActionLabel()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
    }

    /// <summary>Enter or Space pressed while the label has the focus.</summary>
    public event EventHandler? Activated;

    // The announced button role needs a default action, or "invoke" from a screen reader or voice control does
    // nothing: a plain Label's accessible object has none (BAC597.74)
    protected override AccessibleObject CreateAccessibilityInstance() => new ActionAccessibleObject(this);

    private sealed class ActionAccessibleObject(ActionLabel owner) : ControlAccessibleObject(owner)
    {
        public override string DefaultAction => "Press";

        public override void DoDefaultAction()
        {
            if (owner.Enabled) owner.Activated?.Invoke(owner, EventArgs.Empty);
        }
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Enter or Keys.Space || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space && e.Modifiers == Keys.None)
        {
            e.Handled = true;
            // Windows repeats KeyDown while the key is held: one press, one action
            if (!_keyHeld)
            {
                _keyHeld = true;
                Activated?.Invoke(this, EventArgs.Empty);
            }
        }

        base.OnKeyDown(e);
    }

    private bool _keyHeld;

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Enter or Keys.Space) _keyHeld = false;
        base.OnKeyUp(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        base.OnMouseDown(e);
    }

    // Not Enter/Leave: those are not raised when the window loses or regains the focus (BAC597.75)
    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        _keyHeld = false; // the KeyUp goes elsewhere
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
    }
}
