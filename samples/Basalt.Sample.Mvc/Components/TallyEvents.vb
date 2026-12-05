Namespace Global.Basalt.Sample.Mvc.TestEvents
    <Microsoft.AspNetCore.Components.EventHandler("ontally", GetType(TallyEventArgs), True, True)>
    Public Class EventHandlers
    End Class

    Public Class TallyEventArgs
        Inherits EventArgs

        Public Property Amount As Integer
    End Class
End Namespace
