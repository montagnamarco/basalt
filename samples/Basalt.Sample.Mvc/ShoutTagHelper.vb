Imports Microsoft.AspNetCore.Razor.TagHelpers

''' <summary>
''' A tag helper written in Visual Basic, in the site itself: &lt;shout text="hi"&gt;
''' becomes &lt;strong&gt;HI&lt;/strong&gt;. Proves the engine finds the user's own.
''' </summary>
<HtmlTargetElement("shout")>
Public Class ShoutTagHelper
    Inherits TagHelper

    Public Property Text As String

    ''' <summary>Written level-id="2": Razor's naming, not level-i-d.</summary>
    Public Property LevelID As Integer = 1

    Public Overrides Sub Process(context As TagHelperContext, output As TagHelperOutput)
        output.TagName = "strong"
        output.Content.SetContent(If(Text, "").ToUpperInvariant() & New String("!"c, LevelID))
    End Sub

End Class

<HtmlTargetElement("p", Attributes:="[data-mode='featured,local'],[data-kind^=news],[data-path$='.vbhtml']")>
Public Class FeaturedTagHelper
    Inherits TagHelper

    Public Overrides Sub Process(context As TagHelperContext, output As TagHelperOutput)
        output.Attributes.SetAttribute("data-featured", "yes")
    End Sub
End Class

<HtmlTargetElement("callout", Attributes:="[data-mode=normal]")>
<HtmlTargetElement("callout", Attributes:="[data-mode=standalone]", TagStructure:=TagStructure.WithoutEndTag)>
Public Class CalloutTagHelper
    Inherits TagHelper

    Public Overrides Sub Process(context As TagHelperContext, output As TagHelperOutput)
        output.TagName = "aside"
    End Sub
End Class
