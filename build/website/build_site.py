"""Generates the static pages of website/ from one content table, so the header,
footer and head stay identical on every page. The output is plain HTML."""
import html
import math
import re
import sys
import urllib.parse
from pathlib import Path

OUT = Path(__file__).resolve().parents[2] / "website"
FRAGMENTS = Path(__file__).resolve().parent / "features"
E = html.escape
REPO_URL = "https://github.com/montagnamarco/basalt"

BOOTSTRAP_CSS_SRI = "sha384-QWTKZyjpPEjISv5WaRU9OFeRpok6YctnYmDr5pNlyT2bRjXh0JMhjY6hW+ALEwIH"
ICONS_CSS_SRI = "sha384-XGjxtQfXaH2tnPFa9x+ruJTuLE3Aa6LhHSWRr1XeTyhezb4abCG4ccI5AkVDxqC+"
ALPINE_SRI = "sha384-l8f0VcPi/M1iHPv8egOnY/15TDwqgbOR1anMIJWvU6nLRgZVLTLSaNqi/TOoT5Fh"

# ---------------------------------------------------------------- shared bits

FAVICON_SVG = (
    "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 64 64'>"
    "<rect width='64' height='64' rx='14' fill='#17191C'/>"
    "<path d='M32,22.8 L39.97,27.4 L39.97,36.6 L32,41.2 L24.03,36.6 L24.03,27.4 Z' fill='#E4572E'/>"
    "<path d='M49.53,22.8 L57.5,27.4 L57.5,36.6 L49.53,41.2 L41.57,36.6 L41.57,27.4 Z' fill='#6B737C'/>"
    "<path d='M40.77,37.99 L48.73,42.59 L48.73,51.79 L40.77,56.39 L32.8,51.79 L32.8,42.59 Z' fill='#59616A'/>"
    "<path d='M23.23,37.99 L31.2,42.59 L31.2,51.79 L23.23,56.39 L15.27,51.79 L15.27,42.59 Z' fill='#7C858E'/>"
    "<path d='M14.47,22.8 L22.43,27.4 L22.43,36.6 L14.47,41.2 L6.5,36.6 L6.5,27.4 Z' fill='#4F565E'/>"
    "<path d='M23.23,7.61 L31.2,12.21 L31.2,21.41 L23.23,26.01 L15.27,21.41 L15.27,12.21 Z' fill='#666E77'/>"
    "<path d='M40.77,7.61 L48.73,12.21 L48.73,21.41 L40.77,26.01 L32.8,21.41 L32.8,12.21 Z' fill='#5A6169'/>"
    "</svg>"
)
FAVICON = "data:image/svg+xml," + urllib.parse.quote(FAVICON_SVG, safe="/:=' ")


def honeycomb(columns=14, rows=7, radius=30, lit=((5, 2), (9, 4))):
    """A faint hexagon grid, pointy-top, drawn as one SVG path per cell."""
    width = math.sqrt(3) * radius
    paths = []
    for row in range(rows):
        for column in range(columns):
            cx = column * width + (width / 2 if row % 2 else 0) + radius
            cy = row * radius * 1.5 + radius
            points = []
            for corner in range(6):
                angle = math.radians(60 * corner - 90)
                points.append(f"{cx + radius * math.cos(angle):.1f},{cy + radius * math.sin(angle):.1f}")
            klass = ' class="lit"' if (column, row) in lit else ""
            paths.append(f'<path{klass} d="M{" L".join(points)} Z"/>')
    view_w = columns * width + width
    view_h = rows * radius * 1.5 + radius
    return (
        f'<svg class="honeycomb" aria-hidden="true" focusable="false" viewBox="0 0 {view_w:.0f} {view_h:.0f}" '
        f'preserveAspectRatio="xMaxYMid slice">' + "".join(paths) + "</svg>"
    )


NAV = [
    ("index.html", "Overview"),
    ("features.html", "Features"),
    ("packages.html", "Packages"),
    ("index.html#start", "Get started"),
]


def warn(message):
    """Reports a problem without stopping the build."""
    print(f"warning: {message}", file=sys.stderr)


def head(title, description, page, prefix=""):
    """The document head. `prefix` is the way back to the site root ("../" in features/)."""
    return f"""<!doctype html>
<html lang="en" data-bs-theme="dark">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{E(title)}</title>
<meta name="description" content="{E(description)}">
<meta name="color-scheme" content="light dark">
<meta property="og:title" content="{E(title)}">
<meta property="og:description" content="{E(description)}">
<meta property="og:type" content="website">
<link rel="icon" type="image/svg+xml" href="{FAVICON}">
<script>
/* Sets the theme before the first paint so the page does not flash. Alpine takes over afterwards. */
(function () {{
  try {{
    var saved = localStorage.getItem('basalt-theme');
    /* Dark unless the visitor chose light: the site shows an IDE, and dark is how most people run one. */
    var theme = saved === 'light' ? 'light' : 'dark';
    document.documentElement.setAttribute('data-bs-theme', theme);
  }} catch (error) {{}}
}})();
</script>
<link rel="preconnect" href="https://fonts.googleapis.com">
<link rel="preconnect" href="https://fonts.gstatic.com" crossorigin>
<link rel="stylesheet" href="https://fonts.googleapis.com/css2?family=Space+Grotesk:wght@500;600;700&amp;display=swap">
<link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/bootstrap@5.3.3/dist/css/bootstrap.min.css" integrity="{BOOTSTRAP_CSS_SRI}" crossorigin="anonymous">
<link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/bootstrap-icons@1.11.3/font/bootstrap-icons.min.css" integrity="{ICONS_CSS_SRI}" crossorigin="anonymous">
<link rel="stylesheet" href="{prefix}assets/css/site.css">
<script src="{prefix}assets/js/site.js" defer></script>
<script src="https://cdn.jsdelivr.net/npm/alpinejs@3.14.1/dist/cdn.min.js" integrity="{ALPINE_SRI}" crossorigin="anonymous" defer></script>
</head>
<body>
<a class="skip-link" href="#main">Skip to content</a>
"""


def nav(page, prefix=""):
    """The header. `page` is the NAV entry to mark as current; `prefix` as in head()."""
    items = []
    for href, label in NAV:
        current = ' aria-current="page"' if href == page else ""
        items.append(f'<li class="nav-item"><a class="nav-link" href="{prefix}{href}"{current} @click="open = false">{label}</a></li>')
    return f"""<header>
<nav class="navbar navbar-expand-lg site-nav" aria-label="Main" x-data="{{ open: false }}">
  <div class="container">
    <a class="brand navbar-brand m-0" href="{prefix}index.html"><img src="{prefix}assets/img/basalt.svg" alt="" width="32" height="32"><span class="brand-word">Basalt</span></a>
    <div class="d-flex align-items-center gap-2 order-lg-3">
      <button type="button" class="icon-btn" @click="$store.theme.toggle()"
        :aria-label="$store.theme.mode === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'"
        :title="$store.theme.mode === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'"
        aria-label="Switch theme">
        <i class="bi" :class="$store.theme.mode === 'dark' ? 'bi-sun-fill' : 'bi-moon-stars-fill'" aria-hidden="true"></i>
      </button>
      <button type="button" class="icon-btn nav-toggle d-lg-none" @click="open = !open"
        :aria-expanded="open.toString()" aria-controls="site-menu" aria-label="Menu">
        <i class="bi" :class="open ? 'bi-x-lg' : 'bi-list'" aria-hidden="true"></i>
      </button>
    </div>
    <div class="collapse navbar-collapse order-lg-2 justify-content-lg-end me-lg-3" id="site-menu" :class="{{ 'show': open }}">
      <ul class="navbar-nav align-items-lg-center">
        {"".join(items)}
        <li class="nav-item"><a class="nav-link" href="{REPO_URL}" rel="noopener"><i class="bi bi-github" aria-hidden="true"></i> Source</a></li>
      </ul>
    </div>
  </div>
</nav>
</header>
"""


def footer(prefix=""):
    return f"""<footer class="site-footer">
  <div class="container">
    <div class="row g-4">
      <div class="col-lg-5">
        <a class="brand" href="{prefix}index.html"><img src="{prefix}assets/img/basalt.svg" alt="" width="32" height="32"><span class="brand-word">Basalt</span></a>
        <p class="mt-3 mb-0">A cross-platform IDE for Visual Basic .NET, built on Avalonia. MIT licensed. Built from source today: there is no installer and no published release yet.</p>
      </div>
      <div class="col-6 col-lg-3 offset-lg-1">
        <h2>Explore</h2>
        <ul>
          <li><a href="{prefix}index.html">Overview</a></li>
          <li><a href="{prefix}features.html">All features</a></li>
          <li><a href="{prefix}packages.html">Packages and editors</a></li>
          <li><a href="{prefix}index.html#start">Get started</a></li>
        </ul>
      </div>
      <div class="col-6 col-lg-3">
        <h2>Project</h2>
        <ul>
          <li><a href="{REPO_URL}" rel="noopener">Source repository</a></li>
          <li><a href="{REPO_URL}/issues" rel="noopener">Issues</a></li>
          <li><a href="{REPO_URL}/blob/master/LICENSE" rel="noopener">MIT licence</a></li>
        </ul>
      </div>
    </div>
    <p class="fine mb-0">Basalt is named after the rock: cooling lava cracks into hexagonal columns, which is the shape of the logo.</p>
  </div>
</footer>
</body>
</html>
"""


def code(text, lang=""):
    """A code block with a copy button. `text` is already highlighted HTML."""
    return (
        '<div class="codeblock" x-data="codeBlock">'
        f'<pre><code x-ref="code">{text}</code></pre>'
        '<button type="button" class="copy" @click="copy()" :aria-label="copied ? \'Copied\' : \'Copy code\'" '
        ':title="copied ? \'Copied\' : \'Copy code\'" aria-label="Copy code">'
        '<i class="bi" :class="copied ? \'bi-check2\' : (failed ? \'bi-x-lg\' : \'bi-clipboard\')" aria-hidden="true"></i></button>'
        "</div>"
    )


def sh(text):
    """Escapes a shell snippet and greys out its comments.

    The line is split at the first # before escaping. Escaping first would turn
    an apostrophe into &#x27;, and the # of that entity would grey out the rest
    of the line."""
    lines = []
    for line in text.strip("\n").split("\n"):
        command, separator, comment = line.partition("#")
        if separator:
            lines.append(f'{E(command)}<span class="c">{E(separator + comment)}</span>')
        else:
            lines.append(E(line))
    return "\n".join(lines)


# ---------------------------------------------------------------- feature table

# status: None, "new", "wip" (in progress), "no" (not available yet)
CATEGORIES = [
    ("editor", "Editor", "bi-code-slash",
     "A code editor tuned for Visual Basic: Roslyn answers the questions, and the typing follows the conventions Visual Basic programmers know."),
    ("refactor", "Refactoring", "bi-bezier2",
     "Open with Ctrl+. (Quick Actions), the right-click menu or the command palette. Some refactorings show a preview before they apply. They work on Visual Basic projects."),
    ("build", "Build, run and test", "bi-hammer",
     "Build and Run call the real .NET SDK, so what builds in Basalt builds in a terminal and in CI."),
    ("debug", "Debugger", "bi-bug",
     "Debugging uses netcoredbg, which Basalt does not bundle (the setup script installs it). Expressions are written in Visual Basic."),
    ("designers", "Designers", "bi-window-desktop",
     "Two visual designers, and a Windows Forms runtime that makes WinForms programs run on all three desktop systems."),
    ("web", "Web, Razor and Blazor", "bi-globe2",
     "Razor for Visual Basic is a set of packages that also work outside Basalt; the IDE gives them first-class editing."),
    ("data", "Database client", "bi-database",
     "Connect, browse, query and design tables without leaving the IDE."),
    ("tools", "Git, terminal and assistant", "bi-git",
     "The tools around the code."),
    ("custom", "Customisation", "bi-sliders2",
     "Make it look and behave the way you work."),
    ("packages", "Packages and editor extensions", "bi-box-seam",
     "These stand on their own and do not need the IDE. Details and install commands are on the Packages page."),
]

CATEGORY_NAMES = {category[0]: category[1] for category in CATEGORIES}


def strip_tags(text):
    return html.unescape(re.sub(r"<[^>]+>", " ", text))


def plain_text(markup):
    """The text of a title or card text, without tags or entities, on one line.

    Tags are removed without a space, so "<code>Items.Count</code>, <code>x</code>"
    reads "Items.Count, x" as it is written."""
    return " ".join(html.unescape(re.sub(r"<[^>]+>", "", markup)).split())


def slug(title):
    """The page name of a feature: its title in lower case, every run of other characters as one hyphen.

    The rule is applied to the title as it is stored, so "Debug &gt; Restart" gives
    debug-gt-restart. WRITING.md and the fragments already use that name."""
    return re.sub(r"[^a-z0-9]+", "-", title.lower()).strip("-")


F = []


def add(cat, icon, title, text, details=(), keys=(), status=None, words=""):
    feature_slug = slug(title)
    if any(existing["slug"] == feature_slug for existing in F):
        raise ValueError(f"two features would share the page name {feature_slug}.html")
    F.append(dict(cat=cat, icon=icon, title=title, text=text, details=list(details), keys=list(keys), status=status, words=words, slug=feature_slug))


# --- Editor
add("editor", "bi-lightning-charge", "Completion and signature help",
    "The member list opens as you type, or on request. Enter and Tab take the highlighted entry when it matches what you typed, so Enter still starts a new line.",
    ["Typing <code>Str</code> and pressing Tab writes <code>String</code>; after <code>Strq</code> it does not.",
     "When a keyword and a type share a name, the keyword comes first.",
     "Automatic opening can be switched off under Settings &gt; Editor."],
    [("Member list", "Ctrl+Space"), ("Also", "Ctrl+J"), ("Signature help", "Ctrl+Shift+Space")],
    words="intellisense autocomplete")
add("editor", "bi-keyboard", "Typing that behaves like Visual Basic",
    "Keywords and identifiers are corrected as you type, blocks close themselves on Enter, and Implements or Overrides write the members for you.",
    ["<code>end if</code> becomes <code>End If</code>; <code>if x=1 then</code> becomes <code>If x = 1 Then</code>; <code>console.writeline</code> becomes <code>Console.WriteLine</code>.",
     "<code>Then</code> is added to a finished <code>If</code>; the matching <code>End Sub</code> or <code>End If</code> is written on Enter.",
     "XML documentation comments are started for you, and <code>'''</code> comments, <code>Sub New</code> and lambdas are handled.",
     "Strings and comments are left alone. Turn it all off with &#8220;Apply conventions while typing&#8221;."],
    words="autocorrect casing end if")
add("editor", "bi-lightbulb", "Quick info and diagnostics",
    "Hover for the type and documentation of a symbol; errors and warnings appear as squiggles. Both come from Roslyn running inside the IDE with the project's real compilation loaded through MSBuild.",
    ["There is no language server to configure.",
     "A file's problems are shown as soon as it opens."],
    words="hover roslyn squiggles errors")
add("editor", "bi-compass", "Navigation",
    "Jump to a definition, find every use of a symbol, or go straight to a file, a symbol or a line. Backward and Forward retrace your steps.",
    ["Go to File, Go to Symbol in Solution, Go to Symbol in File and Go to Line.",
     "The Outline and References panels list symbols and results."],
    [("Definition", "F12"), ("References", "Shift+F12"), ("Symbol in solution", "Ctrl+T"), ("Line", "Ctrl+G")],
    words="go to definition find references")
add("editor", "bi-search", "Find, replace and search in files",
    "Find and Replace in the open file, with next and previous match, and Find in Files with a Search panel. Replace in Files leaves unsaved edits alone.",
    keys=[("Find", "Ctrl+F"), ("Replace", "Ctrl+H"), ("In files", "Ctrl+Shift+F")])
add("editor", "bi-braces", "Snippets",
    "Type a shortcut and press Tab twice to expand it.",
    ["<code>for</code>, <code>foreach</code>, <code>while</code>, <code>do</code>, <code>if</code>, <code>ifelse</code>, <code>select</code>, <code>try</code>, <code>tryf</code>, <code>sub</code>, <code>function</code>, <code>property</code>, <code>class</code>, <code>module</code>, <code>interface</code>, <code>enum</code>, <code>structure</code>, <code>using</code>, <code>with</code>, <code>ctor</code>, <code>region</code>, and <code>?</code> for <code>Console.WriteLine</code>."])
add("editor", "bi-text-indent-left", "Formatting",
    "Format Document and Format Selection, and formatting on save (on by default). Code is also tidied while you type.",
    ["Keyword spelling and spacing come from Roslyn's own tables and formatter, not from a list kept in the IDE."])
add("editor", "bi-diagram-3", "Object Browser and procedure lists",
    "The Object Browser in the View menu explores types and members; the code window has the familiar Object and Procedure pair of lists.")
add("editor", "bi-layout-sidebar-inset", "Margins, folding and encodings",
    "Code folding, bracket and quote closing, a Git change margin and a breakpoint margin. The status bar shows a file's line ending and encoding; click the encoding to reopen the file as another one.")

# --- Refactoring
add("refactor", "bi-pencil-square", "Rename",
    "Rename a symbol and every use of it.", keys=[("Rename", "F2")], words="refactor")
add("refactor", "bi-scissors", "Extract and inline",
    "Pull a selection out into a method, a variable or a constant, or fold a variable back into its uses.",
    keys=[("Extract Method", "Ctrl+Alt+M"), ("Extract Variable", "Ctrl+Alt+V"), ("Inline Variable", "Ctrl+Alt+N")])
add("refactor", "bi-magic", "Generate and convert",
    "Generate a constructor or a property, convert between If and Select Case, move a type to its own file, or change a method's signature.",
    words="generate constructor property change signature move type")
add("refactor", "bi-sort-alpha-down", "Imports",
    "Add the Imports line for the name under the caret, and sort and remove unused imports.",
    keys=[("Sort and Remove Imports", "Ctrl+Alt+O")])
add("refactor", "bi-lightbulb", "Quick Actions while a solution loads",
    "Ctrl+. offers its fixes even while a solution is still loading.", keys=[("Quick Actions", "Ctrl+.")])

# --- Build
add("build", "bi-hammer", "Build, rebuild and clean",
    "Build Solution runs <code>dotnet build</code>; Rebuild and Clean are in the Build menu and the palette. The toolbar has pickers for the build configuration and the startup project.",
    ["The startup object is chosen from the modules with a <code>Main</code>, the classes with a <code>Shared Main</code> and the forms.",
     "Settings &gt; Toolbar chooses which buttons show."],
    [("Build", "F6")])
add("build", "bi-exclamation-triangle", "Problems and Output",
    "Compiler messages are parsed into a filterable Problems list; double-click an entry to open the file at the line. Output shows the build log.")
add("build", "bi-terminal", "Run programs in a Terminal tab",
    "A console program runs in a Terminal tab named after the project, so <code>Console.ReadLine</code> receives what you type there. The tab stays open after the program ends and shows its exit code.",
    ["Programs with a window, and web projects, keep a redirected run: output goes to the Output panel.",
     "The project's <code>launchSettings.json</code> (environment, arguments, URLs) is honoured. For Visual Basic projects it lives in <code>My Project/</code>."],
    [("Run without debugging", "Ctrl+F5")])
add("build", "bi-fire", "Hot Reload for method bodies",
    "Saving a Visual Basic file while a Ctrl+F5 run is going applies edits inside method and accessor bodies to the running program. Anything else tells you the program needs a restart.",
    ["Roslyn computes the delta and a startup hook in the program applies it.",
     "Basalt reads the build's constants, options and source hashes from its PDB, and turns itself off when it cannot be sure the baseline matches.",
     "Open Windows Forms forms repaint after each update."],
    status="new", words="hot reload edit")
add("build", "bi-arrow-repeat", "Debug &gt; Restart",
    "Stops what is running and starts it again the same way, rebuilding first. A run without debugging is started again only after the old process has really ended.",
    ["Attached processes and debugged tests are refused, because restarting the startup project would start something else."],
    [("Restart", "Ctrl+Shift+F5")], status="new")
add("build", "bi-file-earmark-plus", "New Item with categories, search and preview",
    "Add New Item lists templates by category, with an icon, a description and a preview of the file, and a search box.",
    ["Visual Basic code, Windows Forms forms, dialogs and controls, Avalonia windows, web files, Razor views, layouts, controllers, Blazor components and pages, data files and test classes.",
     "The name is checked as you type and counted up past files that exist. A template the project does not suit is marked and warned about rather than hidden."],
    status="new")
add("build", "bi-folder2-open", "Solutions, projects and Solution Explorer",
    "Open <code>.sln</code> and <code>.slnx</code> files, including projects inside nested solution folders. New Solution offers Visual Basic .NET projects on .NET 10.",
    ["Console, class library, test project, Windows Forms, Avalonia, Web API, web application, Razor Pages, MVC and Blazor.",
     "References (projects, assemblies, packages) and Properties are edited from the Project menu.",
     "Solution Explorer creates, renames, deletes, cuts, copies, pastes, moves, and excludes or includes files."],
    [("New Solution", "Ctrl+Shift+N")])
add("build", "bi-box-arrow-up", "Make executable",
    "File &gt; Make executable publishes the startup project as a release, self-contained, single-file program for the platforms you tick: Windows, macOS and Linux, on x64 and arm64.")
add("build", "bi-clipboard-check", "Test Explorer",
    "Finds tests with <code>dotnet test --list-tests</code> and reads results from the TRX report. It handles the names xUnit, NUnit and MSTest print; the Test Project template uses xUnit.",
    ["Run All, Run Selected, Run Failed and Debug Selected, with a filter by name, class, namespace and outcome.",
     "&#8220;Open Source&#8221; in a test's menu jumps to it."],
    [("Run all tests", "Ctrl+Alt+T")])

# --- Debugger
add("debug", "bi-record-circle", "Breakpoints",
    "Toggle one in the margin. A breakpoint can carry a condition written in Visual Basic and a number of passes to skip first.",
    ["Conditions such as <code>i = 4</code> or <code>name &lt;&gt; &quot;&quot; AndAlso total &gt; 10</code>.",
     "Breakpoints in <code>.vbhtml</code> and <code>.vbrazor</code> files stop while the view or component renders."],
    [("Toggle", "F9"), ("Run to cursor", "Ctrl+F10")])
add("debug", "bi-skip-forward", "Stepping and Break All",
    "Step over, into and out, continue and stop. Break All stops a running program; if it stops in library code with no source, the first frame that has source is selected.",
    keys=[("Over", "F10"), ("Into", "F11"), ("Out", "Shift+F11"), ("Start / continue", "F5"), ("Stop", "Shift+F5")])
add("debug", "bi-layout-three-columns", "Debugger panels",
    "Call Stack, Variables, Breakpoints, Watch and Immediate, all in the View menu. Hover a variable while paused to see its value.")
add("debug", "bi-translate", "Visual Basic expressions",
    "netcoredbg evaluates C#. Watches, hovers and the Immediate window parse your Visual Basic with Roslyn and send its C# reading, so you write <code>Items.Count</code>, <code>x &lt;&gt; 3</code> or <code>Me.Name</code> as in the editor.",
    ["Where VB syntax can mean two things (<code>items(1)</code> is an index or a call), the likelier reading is tried first and the next if the debugger refuses it.",
     "Not evaluable in watches today: <code>If(...)</code> ternaries, <code>Is Nothing</code>, casts, <code>TypeOf</code>, LINQ and the members of arrays."])
add("debug", "bi-eye", "Visual Basic display",
    "Variables, Watch and Call Stack show Visual Basic type names and values: <code>List(Of String)</code>, <code>Integer()</code>, <code>Nothing</code>, <code>Me</code>. Frames read <code>Program.ComputeAsync()</code> and parameters read <code>n As Integer</code>.",
    ["The locals of an <code>Async</code> or <code>Iterator</code> method, and of a lambda that captured variables, appear under their source names and can be watched."])
add("debug", "bi-terminal-dash", "Immediate window",
    "Type <code>?expression</code> or <code>Print expression</code> to evaluate in the paused frame. With no debug session, the line is compiled and run in a separate process against your built project.",
    ["Statements are refused while debugging.",
     "Up and Down recall earlier lines; <code>Debug.Print</code> and <code>Debug.WriteLine</code> output appears there."],
    [("Immediate", "Ctrl+Alt+I")])
add("debug", "bi-exclamation-octagon", "Exceptions",
    "Exception Settings breaks when any exception is thrown, or only on those your code leaves unhandled. At a stop the banner says so and Output names the exception type and message.",
    ["The locals of each of your frames in the call stack can be read."])
add("debug", "bi-plug", "Attach to a process and debug a test",
    "Attach to Process lists the running .NET programs of this user; Stop detaches and leaves the program running. Debug Test in the Test Explorer stops at a breakpoint inside a test.")
add("debug", "bi-window-stack", "Console programs under the debugger",
    "F5 on a console program starts it in a Terminal tab. It waits for the debugger through a .NET startup hook, up to 30 seconds, so breakpoints work from the first line.",
    ["F5 also applies the launch profile's arguments, environment and working directory."])
add("debug", "bi-hourglass-split", "Edit and Continue",
    "Not available. Editing code while stopped at a breakpoint is not supported, and the value of a variable cannot be changed in a compiled program. Hot Reload covers runs without debugging.",
    status="no")

# --- Designers
add("designers", "bi-ui-checks-grid", "Windows Forms designer",
    "Open a form's <code>.vb</code> and <code>.Designer.vb</code> pair for a Designer and a Code view. A toolbox (including controls from referenced libraries and the project's own), a Properties window grouped by category, an Events panel and smart tags.",
    ["Double-click an event to create its handler.",
     "View Code and View Designer switch the two views."],
    [("View code", "F7"), ("View designer", "Shift+F7")])
add("designers", "bi-grid-3x3-gap", "Layout tools",
    "Alignment, distribution, snap to grid and to other controls, rulers, tab order, z-order, copy and paste, undo and redo.")
add("designers", "bi-keyboard", "Designer keyboard and menus",
    "The arrow keys move the selected control, Shift+arrow resizes it, Tab walks the controls in tab order, Esc selects the container. The Edit and Format menus act on the designer in front.",
    ["Lock Controls stops the keys from moving anything.",
     "Format: Align, Make Same Size, Horizontal and Vertical Spacing, Center in Form, Order."])
add("designers", "bi-menu-button-wide", "Menus, components and resources",
    "In-place editing of menus, <code>ToolStrip</code>, <code>StatusStrip</code> and drop-down items. A component tray for non-visual components, container panels, user controls, localizable forms, and a <code>.resx</code> resource editor with image pickers.")
add("designers", "bi-columns-gap", "Avalonia designer",
    "<code>.axaml</code> files open with a Designer and a XAML view, rendered by the real Avalonia engine.",
    ["Toolbox with a filter, drag and drop, selection handles, a Properties panel, a Structure tree and an Events panel.",
     "A row and column editor for <code>Grid</code>, snap guides, rulers, zoom, undo and redo, and Align commands.",
     "Project &gt; Add Window creates a window with Visual Basic or C# code-behind; the VB.NET code-behind is generated and kept in sync."])
add("designers", "bi-laptop", "Windows Forms on Windows, macOS and Linux",
    "The <code>Basalt.WinForms</code> package is the public <code>System.Windows.Forms</code> API on Avalonia and SkiaSharp, so a form looks and runs the same on each desktop system. <code>Basalt.Drawing</code> is <code>System.Drawing</code> on SkiaSharp.",
    ["Visual Studio WinForms projects (<code>net6.0-windows</code> and later with <code>UseWindowsForms</code>) are retargeted at build time off Windows, without touching your project files.",
     "Not supported: native window handles, <code>WndProc</code>, <code>CreateParams</code>, P/Invoke needing an <code>HWND</code>, ActiveX / COM controls and the Internet Explorer based <code>WebBrowser</code>."],
    words="winforms system.windows.forms skia")

# --- Web
add("web", "bi-filetype-html", "Razor views in Visual Basic (.vbhtml)",
    "MVC and Razor Pages views written in Visual Basic. They compile at build time into classes in your assembly, so there is no first-request delay and no Razor SDK dependency at run time.",
    ["One call, <code>AddVbViews()</code>, registers the hooks; MVC, dependency injection and model binding stay stock ASP.NET Core."],
    words="razor mvc razor pages")
add("web", "bi-puzzle", "Blazor components (.vbrazor)",
    "A <code>.vbrazor</code> file is the Visual Basic counterpart of <code>.razor</code>, compiled into a real <code>ComponentBase</code>.",
    ["Routing, parameters, event handlers, child components, <code>ChildContent</code> and named fragments, <code>@bind</code>, cascading values and generics with inferred type arguments.",
     "CSS isolation (<code>Counter.vbrazor.css</code>), collocated JavaScript, and component libraries written in Visual Basic.",
     "The Blazor template supports Server, WebAssembly, Auto and no interactivity."])
add("web", "bi-file-earmark-code", ".vbpage pages",
    "Classic ASP, modernised: a page is a file, a URL is a path, and in development you save the file and refresh the browser. In production the same pages are compiled in.",
    ["Under active development: the newest part of the repository and the most likely to change."],
    status="wip")
add("web", "bi-braces-asterisk", "Editor support for templates",
    "Colouring, completion (including the model's members), diagnostics, hover, go to definition, find references and formatting for <code>.vbhtml</code>, <code>.vbrazor</code> and <code>.vbpage</code>, all from the same parser the compiler uses.",
    ["Show Generated Code displays the Visual Basic generated from a template; the editor menu has Extract to Partial View."],
    [("Show Generated Code", "Ctrl+Alt+G")])
add("web", "bi-rocket-takeoff", "Web project templates",
    "New Solution creates Web API, Web Application, Razor Pages, MVC and Blazor projects in Visual Basic.")

# --- Database
add("data", "bi-plug", "Four database engines",
    "SQLite (a file), SQL Server (Windows authentication, encrypt and trust-certificate options), PostgreSQL (SSL mode), and MySQL and MariaDB.",
    ["Add Connection has a Test Connection button and an advanced connection string field.",
     "Other databases are not supported yet. Passwords are stored apart from the settings file."],
    [("Database Explorer", "Ctrl+Alt+S")])
add("data", "bi-diagram-2", "Database Explorer",
    "A tree of connections, tables, views, columns with key marks, indexes and foreign keys, with icons and a filter box.",
    ["Script As writes SELECT, INSERT, UPDATE, DELETE and CREATE for a table in its dialect.",
     "Properties counts a table's rows, columns, indexes and foreign keys without blocking the interface."])
add("data", "bi-table", "Data grid",
    "Open Data shows a table in a paged grid with a WHERE filter. Add and delete rows, set NULL, save or discard.",
    ["Views and tables without a primary key are read-only.",
     "Select Top 1000, export to CSV, or copy with headers."])
add("data", "bi-braces", "SQL editor",
    "New Query opens an editor with several result sets and server messages. A running statement can be cancelled, and Ctrl+S saves the <code>.sql</code> file.",
    ["The last fifty queries of each connection are kept, and password statements are never recorded."],
    [("New query", "Ctrl+Alt+Q"), ("Run", "F5 / Ctrl+Enter")])
add("data", "bi-bounding-box", "Table designer and diagrams",
    "Design Table and New Table open a grid of columns: name, type, nullable, key, default and identity. Saving shows the script first and runs it in a transaction.",
    ["The database diagram draws tables with their keys and the foreign keys between them; it pans, zooms and remembers where each box was put.",
     "SQLite, whose ALTER is limited, rebuilds the table the way SQLite documents."],
    status="new")

# --- Tools
add("tools", "bi-git", "Git",
    "Uses the <code>git</code> executable. The Git menu opens Changes (stage, discard, commit), Branches, History with the commit graph and a Diff view, and runs Fetch, Pull and Push.",
    ["Start a Repository Here runs <code>git init -b main</code>, writes a <code>.gitignore</code> and makes a first commit.",
     "The editor margin marks changed lines."])
add("tools", "bi-terminal", "Integrated terminal",
    "A terminal in the solution's folder, one session per tab. It runs your shell through a pseudo-terminal on macOS and Linux and through ConPTY on Windows.",
    ["Settings &gt; Terminal chooses another shell, the font size and the scrollback.",
     "It shows text only: colours and cursor-addressing programs such as <code>vim</code> are not rendered.",
     "The ConPTY path on Windows was not exercised in the latest verification round."],
    [("New terminal", "Ctrl+`")])
add("tools", "bi-robot", "AI assistant",
    "A panel that talks to Claude, Gemini or ChatGPT with your own API key. Explain, Fix the error, Document, Generate tests, or Ask.",
    ["The assistant can read the solution with tools and propose edits, which you review as diffs and accept or reject one by one. Nothing is written without your approval.",
     "The open file and the current errors are sent with a question by default; both are switches in Settings.",
     "Inline suggestions are off by default.",
     "Keys go to the macOS Keychain, to a DPAPI-protected file on Windows, and to a user-only readable file on Linux (not encrypted). They are never in the settings file."],
    [("Assistant", "Ctrl+Shift+A")])

# --- Customisation
add("custom", "bi-palette", "Themes and density",
    "Light, Dark, Follow the system, Visual Studio Blue, High Contrast Light, High Contrast Dark, Solarized Light and Solarized Dark. Density is Comfortable or Compact.")
add("custom", "bi-keyboard", "Keyboard schemes",
    "Basalt, Visual Studio and Visual Studio Code schemes. Any command can be rebound, and Settings warns when a key is already taken.",
    ["Two-key shortcuts such as Ctrl+K, Ctrl+D run; the status bar says the IDE is waiting for the second key.",
     "Shortcuts follow Visual Studio's wherever they could."],
    [("Settings", "Ctrl+,")])
add("custom", "bi-command", "Command palette and layout",
    "Find and run any command by name. Panels dock, split and float; View &gt; Reset Layout restores the default. Settings apply as you change them and are saved in <code>~/.basalt/settings.json</code>.",
    keys=[("Command palette", "Ctrl+Shift+P")])
add("custom", "bi-puzzle", "Plugins",
    "A small host interface lets a plugin add commands and toolbox controls and write to the Output panel. A manifest beside the assembly names the lowest IDE version it needs.",
    ["A sample plugin written in Visual Basic is in the repository."],
    status="wip")

# --- Packages
add("packages", "bi-box-seam", "Razor for Visual Basic packages",
    "<code>Basalt.Razor.Vb</code> (source generator, parser, runtime), <code>Basalt.Razor.Vb.AspNetCore</code> (<code>AddVbViews</code>), <code>Basalt.Razor.Vb.Hosting</code> (<code>.vbpage</code>). They work in Visual Studio, Rider and VS Code without Basalt installed.",
    ["Not on nuget.org yet: build them with <code>build/pack.sh</code> or <code>build/pack.ps1</code>."],
    status="wip")
add("packages", "bi-layout-text-window", "Basalt.Templates",
    "<code>dotnet new</code> templates with <code>-lang VB</code>: <code>mvc</code>, <code>webapp</code>, <code>webapi</code>, <code>web</code>, <code>blazor</code> and <code>vbpages</code>.")
add("packages", "bi-laptop", "Basalt.WinForms and Basalt.Drawing",
    "Windows Forms for .NET on Windows, macOS and Linux, for Visual Basic and C# projects targeting plain <code>net10.0</code>.")
add("packages", "bi-plug", "Editor extensions for VS Code, Rider and Visual Studio",
    "They start the same language server, <code>vbrazor-langserver</code>, which answers completion, hover, diagnostics, go to definition, signature help, symbols and folding for Razor in Visual Basic.",
    ["The three extensions have not been run end to end inside their editors yet, and none is published to a marketplace."],
    status="wip")


STATUS_LABELS = {"new": ("New", "badge-new"), "wip": ("In progress", "badge-wip"), "no": ("Not available", "badge-no")}


def status_badge(item):
    """The status badge of a feature, or an empty string when it has no status."""
    if not item["status"]:
        return ""
    label, css = STATUS_LABELS[item["status"]]
    return f'<span class="badge-status {css}">{label}</span>'


def keys_html(item):
    """The keyboard shortcuts of a feature as <kbd> pairs, or an empty string when it has none."""
    if not item["keys"]:
        return ""
    return '<p class="keys">' + "".join(f"<span>{E(label)} <kbd>{E(combo)}</kbd></span>" for label, combo in item["keys"]) + "</p>"


def feature_card(item, index):
    badge = status_badge(item)

    details = ""
    if item["details"]:
        details = "<details><summary>Details</summary><ul>" + "".join(f"<li>{d}</li>" for d in item["details"]) + "</ul></details>"

    keys = keys_html(item)

    more = ""
    if fragment_exists(item):
        more = f'<a class="more" href="features/{item["slug"]}.html">Read more <i class="bi bi-arrow-right" aria-hidden="true"></i></a>'

    haystack = " ".join([item["title"], item["text"], " ".join(item["details"]), item["words"],
                         " ".join(label + " " + combo for label, combo in item["keys"]),
                         dict((c[0], c[1]) for c in CATEGORIES)[item["cat"]]])
    search = re.sub(r"\s+", " ", strip_tags(haystack)).strip().lower()

    return f"""      <div class="col-md-6 col-xl-4" data-feature data-cat="{item['cat']}" data-search="{E(search, quote=True)}" x-show="matches($el)">
        <article class="feature">
          <div class="feature-head"><span class="hex hex-sm" aria-hidden="true"><i class="bi {item['icon']}"></i></span><h3>{item['title']}</h3>{badge}</div>
          <p>{item['text']}</p>
          {details}
          {keys}{more}
        </article>
      </div>
"""


def build_features():
    counts = {c[0]: sum(1 for f in F if f["cat"] == c[0]) for c in CATEGORIES}
    tabs = [f'<li><button type="button" @click="category = \'all\'" :aria-pressed="(category === \'all\').toString()" aria-pressed="true">All <span class="n">{len(F)}</span></button></li>']
    for cid, name, icon, _ in CATEGORIES:
        tabs.append(
            f'<li><button type="button" @click="category = \'{cid}\'" :aria-pressed="(category === \'{cid}\').toString()" aria-pressed="false">'
            f'<i class="bi {icon}" aria-hidden="true"></i>{name} <span class="n">{counts[cid]}</span></button></li>')

    groups = []
    for cid, name, icon, lede in CATEGORIES:
        cards = "".join(feature_card(f, i) for i, f in enumerate(F) if f["cat"] == cid)
        extra = ""
        if cid == "packages":
            extra = '<p class="mt-3"><a href="packages.html">See the Packages page for install commands and the status of each extension <i class="bi bi-arrow-right" aria-hidden="true"></i></a></p>'
        groups.append(f"""  <section class="group" id="{cid}" aria-labelledby="h-{cid}" x-show="groupVisible($el)">
    <div class="container">
      <div class="group-head"><span class="hex hex-ember" aria-hidden="true"><i class="bi {icon}"></i></span><h2 id="h-{cid}">{name}</h2></div>
      <p class="group-lede">{lede}</p>
      <div class="row g-3 g-lg-4">
{cards}      </div>
      {extra}
    </div>
  </section>
""")

    body = head("Features | Basalt, an IDE for Visual Basic .NET",
                "Every feature of Basalt, the cross-platform Visual Basic .NET IDE: editor, refactoring, build, debugger, designers, Razor and Blazor, database client, Git, terminal and AI assistant.",
                "features.html")
    body += nav("features.html")
    body += f"""<main id="main" x-data="featureFilter" @keydown.window.slash="focusSearch($event)">
  <div class="page-head">
    {honeycomb(columns=16, rows=5)}
    <div class="container">
      <p class="eyebrow">Features</p>
      <h1>What Basalt does</h1>
      <p class="lead mb-0" style="max-width:46rem">Every feature below is in the code today unless it carries a badge: <span class="badge-status badge-new">New</span> for what landed recently, <span class="badge-status badge-wip">In progress</span> or <span class="badge-status badge-no">Not available</span> where the work is unfinished. Shortcuts are the defaults of the Basalt keyboard scheme; on macOS Ctrl is Cmd, except for the completion keys.</p>
    </div>
  </div>

  <div class="filterbar">
    <div class="container">
      <form role="search" class="search-box" @submit.prevent>
        <label for="feature-search" class="visually-hidden">Search features</label>
        <i class="bi bi-search" aria-hidden="true"></i>
        <input id="feature-search" type="search" placeholder="Search features, e.g. breakpoint, Git, Razor" autocomplete="off" x-model="query" x-ref="search">
        <kbd class="slash" x-show="query === ''" aria-hidden="true">/</kbd>
        <button type="button" class="clear" x-show="query !== ''" x-cloak @click="query = ''; $refs.search.focus()" aria-label="Clear search"><i class="bi bi-x-lg" aria-hidden="true"></i></button>
      </form>
      <ul class="cat-tabs" aria-label="Filter by category">
        {"".join(tabs)}
      </ul>
      <div class="result-line">
        <span role="status" aria-live="polite">Showing <strong x-text="visible">{len(F)}</strong> of <span x-text="total">{len(F)}</span> features<template x-if="filtered"><button type="button" class="link-btn ms-2" @click="reset()">Clear filters</button></template></span>
        <span>
          <button type="button" class="link-btn" x-show="!expanded" x-cloak @click="setExpanded(true)">Expand all details</button>
          <button type="button" class="link-btn" x-show="expanded" x-cloak @click="setExpanded(false)">Collapse all details</button>
        </span>
      </div>
    </div>
  </div>

  <div class="empty container" x-show="visible === 0" x-cloak>
    <p class="lead">No feature matches that search.</p>
    <button type="button" class="btn btn-line" @click="reset()">Show every feature</button>
  </div>

{"".join(groups)}
  <div class="pb-5"></div>
</main>
"""
    body += footer()
    (OUT / "features.html").write_text(body, encoding="utf-8")


# ---------------------------------------------------------------- index

def ide_mock():
    return """<figure class="m-0">
  <div class="ide-mock" aria-hidden="true">
    <div class="bar"><span class="dot"></span><span class="dot"></span><span class="dot"></span><span class="title">Program.vb &mdash; Anagrafica &mdash; Basalt</span></div>
    <div class="body">
      <div class="tree">
        <div>&#9662; Anagrafica</div>
        <div class="ind">&#9656; My Project</div>
        <div class="ind sel">Program.vb</div>
        <div class="ind">Form1.vb</div>
        <div class="ind">Form1.Designer.vb</div>
      </div>
      <div class="code">
        <div class="ln"><b>1</b><span><span class="k">Module</span> Program</span></div>
        <div class="ln"><b>2</b><span>    <span class="k">Sub</span> Main()</span></div>
        <div class="ln"><b>3</b><span>        <span class="k">Dim</span> name = <span class="t">Console</span>.ReadLine()</span></div>
        <div class="ln hit"><b>4</b><span>        <span class="k">If</span> name.Length &gt; <span class="s">0</span> <span class="k">Then</span></span></div>
        <div class="ln"><b>5</b><span>            <span class="t">Console</span>.WriteLine(<span class="s">"Hello, "</span> &amp; name)</span></div>
        <div class="ln"><b>6</b><span>        <span class="k">End If</span></span></div>
        <div class="ln"><b>7</b><span>    <span class="k">End Sub</span></span></div>
        <div class="ln"><b>8</b><span><span class="k">End Module</span></span></div>
      </div>
    </div>
    <div class="panel">
      <div class="tabs"><span>Problems</span><span class="on">Terminal</span><span>Variables</span><span>Watch</span></div>
      <div><span class="c">$</span> Basalt: stopped at breakpoint, Program.vb line 4</div>
    </div>
    <div class="status"><span>Visual Basic</span><span>Ln 4, Col 12 &middot; UTF-8 &middot; LF</span></div>
  </div>
  <figcaption class="figure-note">An illustration of the window&#8217;s layout, drawn in HTML. It is not a screenshot.</figcaption>
</figure>"""


OVERVIEW = [
    ("editor", "bi-code-slash", "An editor that types like Visual Basic",
     "<code>end if</code> becomes <code>End If</code> as you type. Completion, quick info, navigation, snippets and formatting, with Roslyn answering inside the IDE."),
    ("refactor", "bi-bezier2", "Refactoring",
     "Rename, Extract Method, Extract Variable, Inline Variable, Generate Constructor, Change Signature, imports tidy-up, with previews."),
    ("build", "bi-hammer", "Build, run, test",
     "Real <code>dotnet build</code> and <code>dotnet run</code>, console programs in a Terminal tab, Hot Reload for method bodies, a Test Explorer for xUnit, NUnit and MSTest."),
    ("debug", "bi-bug", "A debugger that speaks Visual Basic",
     "Breakpoints, stepping, Watch and Immediate with Visual Basic expressions, async locals, exception stops, attach to a process."),
    ("designers", "bi-window-desktop", "Visual designers",
     "A Windows Forms designer and an Avalonia designer, and a WinForms runtime that runs on Windows, macOS and Linux."),
    ("web", "bi-globe2", "Web in Visual Basic",
     "<code>.vbhtml</code> views, <code>.vbrazor</code> Blazor components and <code>.vbpage</code> pages that compile, complete and stop at breakpoints."),
    ("data", "bi-database", "Database client",
     "SQLite, SQL Server, PostgreSQL, MySQL and MariaDB: explorer, data grid, SQL editor, table designer and diagrams."),
    ("tools", "bi-git", "Git, terminal, assistant",
     "Stage and commit, branch and diff, an integrated terminal, and an AI assistant whose edits you review as diffs."),
]


def build_index():
    cards = []
    for cid, icon, title, text in OVERVIEW:
        cards.append(f"""      <div class="col-sm-6 col-lg-3">
        <a class="card-tile" href="features.html#{cid}">
          <span class="hex" aria-hidden="true"><i class="bi {icon}"></i></span>
          <h3>{title}</h3>
          <p>{text}</p>
          <span class="more">See details <i class="bi bi-arrow-right" aria-hidden="true"></i></span>
        </a>
      </div>
""")

    recent = [
        ("bi-fire", "Hot Reload for method bodies", "Save a Visual Basic file during a Ctrl+F5 run and edits inside method and accessor bodies reach the running program."),
        ("bi-arrow-repeat", "Debug &gt; Restart", "Ctrl+Shift+F5 stops a run or a debug session and starts it again the same way, after a rebuild."),
        ("bi-file-earmark-plus", "New Item dialog", "Categories, search and a preview of the file, with templates for every kind of project."),
        ("bi-bounding-box", "Table designer and database diagrams", "Design tables, see the script before it runs, and draw the foreign keys between them."),
        ("bi-plug", "Attach, exceptions, single-test debugging", "Attach to a running .NET process, break when any exception is thrown, debug one test."),
    ]
    recent_html = "".join(
        f'<li><span class="hex hex-sm" aria-hidden="true"><i class="bi {i}"></i></span><div><strong>{t}</strong><span>{d}</span></div></li>'
        for i, t, d in recent)

    why = [
        ("Visual Basic is the first language, not an afterthought",
         "New Solution offers Visual Basic .NET projects on .NET 10. Visual Basic tooling has lived almost entirely in Visual Studio on Windows; Basalt does not depend on it."),
        ("The toolchain is the one you already ship with",
         "Build and Run call <code>dotnet build</code> and <code>dotnet run</code>. If it builds in Basalt, it builds in a terminal and in CI. IntelliSense is Roslyn, which Visual Studio also uses for Visual Basic."),
        ("One parser, everywhere",
         "The compiler, the source generator, the language server and the IDE run the same parser for Razor in Visual Basic. An editor and a build cannot disagree about what a view means."),
        ("The platform does not matter",
         "One IDE for Windows, macOS and Linux, and Windows Forms programs that run on all three, so a Visual Basic team is not tied to one operating system."),
    ]
    why_html = "".join(
        f'<div class="col-md-6"><div class="why-item"><span class="hex hex-ember hex-sm" aria-hidden="true"><i class="bi bi-check2"></i></span><div><h3>{t}</h3><p>{d}</p></div></div></div>'
        for t, d in why)

    clone = sh("""
git clone https://github.com/montagnamarco/basalt.git
cd basalt
dotnet build Basalt.slnx
dotnet run --project src/Basalt.Shell
""")
    open_solution = sh("""
dotnet run --project src/Basalt.Shell -- path/to/MyApp.sln
""")
    check_unix = sh("""
build/setup-dev.sh --check     # lists what is present or missing, installs nothing
build/setup-dev.sh             # also installs netcoredbg into ~/.basalt/debugger/<rid>
""")
    check_win = sh("""
build\\setup-dev.ps1 -Check     # lists what is present or missing, installs nothing
build\\setup-dev.ps1            # also installs netcoredbg (and LLVM through winget)
""")
    bundle = sh("""
build/bundle-macos.sh                      # Apple silicon
build/bundle-macos.sh artifacts osx-x64    # Intel
""")
    pack = sh("""
build/pack.sh                                       # packs the NuGet packages into artifacts/
dotnet new install artifacts/Basalt.Templates.1.0.0.nupkg
dotnet new mvc -lang VB -o MySite
cd MySite && dotnet run
""")

    body = head("Basalt | A cross-platform IDE for Visual Basic .NET",
                "Basalt is an IDE for Visual Basic .NET that runs on Windows, macOS and Linux. Roslyn IntelliSense, real MSBuild, a debugger, WinForms and Avalonia designers, Razor and Blazor in Visual Basic. MIT licensed, built on Avalonia.",
                "index.html")
    body += nav("index.html")
    body += f"""<main id="main">
  <section class="hero" aria-labelledby="hero-title">
    {honeycomb()}
    <div class="container">
      <div class="row align-items-center g-5">
        <div class="col-lg-6">
          <p class="eyebrow">IDE for Visual Basic .NET</p>
          <h1 id="hero-title">Visual Basic, on <em>every</em> desktop.</h1>
          <p class="lead mt-3">Basalt is an integrated development environment for Visual Basic on modern .NET. It runs on Windows, macOS and Linux, builds with the real .NET SDK, answers IntelliSense with Roslyn inside its own process, and types the way Visual Basic does on Windows.</p>
          <div class="d-flex flex-wrap gap-3 mt-4">
            <a class="btn btn-ember" href="#start">Get started</a>
            <a class="btn btn-line" href="features.html">Explore the features</a>
          </div>
          <ul class="chips" aria-label="Facts">
            <li>MIT licensed</li><li>.NET 10</li><li>Built on Avalonia</li><li>Windows &middot; macOS &middot; Linux</li>
          </ul>
        </div>
        <div class="col-lg-6">
          {ide_mock()}
        </div>
      </div>
    </div>
  </section>

  <section class="section" id="overview" aria-labelledby="overview-title">
    <div class="container">
      <div class="section-head">
        <h2 id="overview-title">Everything a Visual Basic project needs</h2>
        <p>From the first keystroke to a debugged, tested and committed program, in one window. Each card leads to the full list.</p>
      </div>
      <div class="row g-3 g-lg-4">
{"".join(cards)}      </div>
    </div>
  </section>

  <section class="section section-alt" id="recent" aria-labelledby="recent-title">
    <div class="container">
      <div class="row g-5">
        <div class="col-lg-5">
          <h2 id="recent-title">Recently added</h2>
          <p class="lead mt-3">Basalt is under active development. These landed in the latest commits.</p>
          <a href="features.html">All features <i class="bi bi-arrow-right" aria-hidden="true"></i></a>
        </div>
        <div class="col-lg-7">
          <ul class="recent">{recent_html}</ul>
        </div>
      </div>
    </div>
  </section>

  <section class="section" id="why" aria-labelledby="why-title">
    <div class="container">
      <div class="section-head">
        <h2 id="why-title">Why Basalt</h2>
        <p>Visual Basic is alive on .NET, but its tooling lives almost entirely in Visual Studio on Windows.</p>
      </div>
      <div class="row g-4 g-lg-5">{why_html}</div>
      <p class="note mt-5 mb-0"><strong>What it is not.</strong> Basalt is not a Visual Studio clone. It is Visual Basic only: C# files get colour and nothing else, although <code>.csproj</code> and solution files open. There is no installer and no published release yet.</p>
    </div>
  </section>

  <section class="section section-alt" id="platforms" aria-labelledby="platforms-title">
    <div class="container">
      <div class="section-head">
        <h2 id="platforms-title">Platforms</h2>
        <p>One source tree for all three, on x64 and arm64.</p>
      </div>
      <div class="row g-3 g-lg-4">
        <div class="col-md-4"><div class="card-tile platform">
          <span class="hex" aria-hidden="true"><i class="bi bi-windows"></i></span>
          <h3>Windows</h3>
          <ul><li>Needs the .NET 10 SDK; PowerShell for the setup script.</li><li>The terminal runs through ConPTY. That path was not exercised in the latest verification round.</li></ul>
        </div></div>
        <div class="col-md-4"><div class="card-tile platform">
          <span class="hex" aria-hidden="true"><i class="bi bi-apple"></i></span>
          <h3>macOS</h3>
          <ul><li>macOS 13 or later, Apple silicon or Intel.</li><li>A script assembles a self-contained <code>Basalt.app</code>; it is the only packaging script today.</li></ul>
        </div></div>
        <div class="col-md-4"><div class="card-tile platform">
          <span class="hex" aria-hidden="true"><i class="bi bi-terminal"></i></span>
          <h3>Linux</h3>
          <ul><li>Any distribution the .NET 10 SDK and Avalonia support.</li><li>Verification across distributions is still in progress.</li></ul>
        </div></div>
      </div>
      <p class="mt-4 mb-0 text-muted-2">File &gt; Make executable also publishes your programs as self-contained single files for Windows, macOS and Linux, on x64 and arm64.</p>
    </div>
  </section>

  <section class="section" id="start" aria-labelledby="start-title">
    <div class="container">
      <div class="section-head">
        <h2 id="start-title">Get started</h2>
        <p>Basalt is built from source for now. Nothing is published to NuGet or installable by download yet.</p>
      </div>
      <div class="row">
        <div class="col-lg-9">
          <ol class="steps">
            <li>
              <h3>Check the prerequisites</h3>
              <p>The <strong>.NET SDK 10</strong> and <strong>git</strong> are all you need to build and use the IDE. <strong>netcoredbg</strong> is needed for debugging only; without it Basalt tells you and runs the program without debugging.</p>
              <div x-data="osTabs">
                <div class="os-tabs" role="group" aria-label="Operating system">
                  <button type="button" @click="os = 'unix'" :aria-pressed="(os === 'unix').toString()" aria-pressed="true">macOS / Linux</button>
                  <button type="button" @click="os = 'windows'" :aria-pressed="(os === 'windows').toString()" aria-pressed="false">Windows</button>
                </div>
                <div x-show="os === 'unix'">{code(check_unix)}</div>
                <div x-show="os === 'windows'" x-cloak>{code(check_win)}</div>
              </div>
            </li>
            <li>
              <h3>Build and run the IDE</h3>
              {code(clone)}
              <p>Open a solution straight away by passing its path:</p>
              {code(open_solution)}
              <p class="mb-0">On macOS, <code>build/bundle-macos.sh</code> publishes the IDE self-contained and assembles <code>Basalt.app</code>:</p>
              {code(bundle)}
            </li>
            <li>
              <h3>Create a first project</h3>
              <p>Choose <strong>File &gt; New Solution</strong> (Ctrl+Shift+N) and pick <em>Console Application</em> under Visual Basic .NET. Open <code>Program.vb</code>, type <code>console.writeline("Hi")</code> and watch it become <code>Console.WriteLine("Hi")</code>. Build with F6, run with Ctrl+F5, press F9 on a line and F5 to stop there.</p>
            </li>
            <li>
              <h3>Or use the packages without the IDE</h3>
              <p>The Razor for Visual Basic packages and the templates work in Visual Studio, Rider and VS Code. They are not on nuget.org yet, so build them locally and install the templates from <code>artifacts/</code>:</p>
              {code(pack)}
              <p class="mb-0"><a href="packages.html">More on the packages <i class="bi bi-arrow-right" aria-hidden="true"></i></a></p>
            </li>
          </ol>
        </div>
      </div>
    </div>
  </section>
</main>
"""
    body += footer()
    (OUT / "index.html").write_text(body, encoding="utf-8")


# ---------------------------------------------------------------- packages

def build_packages():
    mvc_ref = (
        '<span class="c">&lt;!-- in the project file --&gt;</span>\n'
        '&lt;PackageReference Include="Basalt.Razor.Vb.AspNetCore" Version="1.0.0" /&gt;\n\n'
        '<span class="c">\' in Program.vb</span>\n'
        'builder.Services.AddControllersWithViews()\n'
        'builder.Services.AddVbViews()   <span class="c">\' the single call that makes .vbhtml work</span>'
    )
    blazor = (
        '<span class="k">@Page</span> <span class="s">"/counter"</span>\n'
        '<span class="k">@rendermode</span> InteractiveServer\n\n'
        '&lt;h1&gt;@Title&lt;/h1&gt;\n'
        '&lt;p role="status"&gt;Current count: @currentCount&lt;/p&gt;\n'
        '&lt;button @onclick="AddressOf IncrementCount"&gt;Click me&lt;/button&gt;\n\n'
        '<span class="k">@Code</span>\n'
        '    &lt;Global.Microsoft.AspNetCore.Components.Parameter&gt;\n'
        '    <span class="k">Public Property</span> Title <span class="k">As String</span> = <span class="s">"Counter"</span>\n\n'
        '    <span class="k">Private</span> currentCount <span class="k">As Integer</span>\n\n'
        '    <span class="k">Private Sub</span> IncrementCount()\n'
        '        currentCount += 1\n'
        '    <span class="k">End Sub</span>\n'
        '<span class="k">End Code</span>'
    )
    vbpage = (
        '&lt;%@ Import Namespace="System.Linq" %&gt;\n'
        '&lt;html&gt;\n'
        '  &lt;body&gt;\n'
        '    &lt;h1&gt;Hello&lt;/h1&gt;\n'
        '    &lt;% For i = 1 To 3 %&gt;\n'
        '      &lt;p&gt;Line &lt;%= i %&gt;&lt;/p&gt;\n'
        '    &lt;% Next %&gt;\n'
        '  &lt;/body&gt;\n'
        '&lt;/html&gt;'
    )
    winforms = (
        '&lt;Project Sdk="Microsoft.NET.Sdk"&gt;\n'
        '  &lt;PropertyGroup&gt;\n'
        '    &lt;OutputType&gt;WinExe&lt;/OutputType&gt;\n'
        '    &lt;TargetFramework&gt;net10.0&lt;/TargetFramework&gt;\n'
        '  &lt;/PropertyGroup&gt;\n'
        '  &lt;ItemGroup&gt;\n'
        '    &lt;PackageReference Include="Basalt.WinForms" Version="0.1.0" /&gt;\n'
        '  &lt;/ItemGroup&gt;\n'
        '&lt;/Project&gt;'
    )
    lang_server = sh("""
dotnet publish src/Basalt.Razor.Vb.LanguageServer -c Release -r osx-arm64 \\
  --self-contained -o extensions/vscode-vbrazor/server
""")
    tmpl = sh("""
dotnet new install Basalt.Templates          # once the package is published; locally: artifacts/Basalt.Templates.1.0.0.nupkg
dotnet new uninstall Basalt.Templates
""")

    body = head("Packages and editor extensions | Basalt",
                "The Razor for Visual Basic packages, project templates, Basalt.WinForms and the VS Code, Rider and Visual Studio extensions that come with Basalt. They work without the IDE.",
                "packages.html")
    body += nav("packages.html")
    body += f"""<main id="main">
  <div class="page-head">
    {honeycomb(columns=16, rows=5)}
    <div class="container">
      <p class="eyebrow">Packages</p>
      <h1>Packages that stand on their own</h1>
      <p class="lead mb-0" style="max-width:46rem">The repository holds more than the IDE: Razor for Visual Basic, Blazor components in Visual Basic, <code>.vbpage</code> pages, project templates and Windows Forms for .NET on all three desktop systems. None of them depends on the IDE.</p>
    </div>
  </div>

  <section class="section" aria-labelledby="notpub">
    <div class="container">
      <p class="note mb-5" id="notpub"><strong>Not on nuget.org yet.</strong> All of the packages build and are verified end to end by <code>build/pack.sh</code> (or <code>build/pack.ps1</code> on Windows), which installs the templates, creates a project through <code>dotnet new</code>, restores it from a feed and checks that the views became classes. They have not been published. Until they are, build them locally and restore from <code>artifacts/</code>.</p>

      <div class="section-head mb-4">
        <h2 id="razor">Razor for Visual Basic</h2>
        <p>Razor&#8217;s own compiler hardwires C# into its parser, so Basalt has its own parser and reuses the rest of the idea: the same phases, the same source-mapping discipline, and the generated-class shape ASP.NET Core already knows how to load. A compiled view looks to ASP.NET Core exactly like one the C# Razor compiler produced.</p>
      </div>
      <div class="table-wrap mb-5">
        <table class="table">
          <caption class="visually-hidden">The four packages</caption>
          <thead><tr><th scope="col">Package</th><th scope="col">What it is for</th><th scope="col">When you need it</th></tr></thead>
          <tbody>
            <tr><th scope="row"><code>Basalt.Razor.Vb.AspNetCore</code></th><td>Serves <code>.vbhtml</code> views from MVC and Razor Pages.</td><td>Any web project with Razor views. Start here: it pulls in the generator.</td></tr>
            <tr><th scope="row"><code>Basalt.Razor.Vb</code></th><td>The compiler: source generator, parser, runtime.</td><td>Comes in with the one above. Reference it directly only for views outside a web app.</td></tr>
            <tr><th scope="row"><code>Basalt.Razor.Vb.Hosting</code></th><td><code>.vbpage</code> pages, compiled while the site runs.</td><td>Only for Classic ASP-style pages.</td></tr>
            <tr><th scope="row"><code>Basalt.Templates</code></th><td><code>dotnet new</code> templates for Visual Basic web projects.</td><td>Installed once per machine, not referenced by a project.</td></tr>
          </tbody>
        </table>
      </div>

      <div class="row g-4 mb-5">
        <div class="col-lg-6">
          <h3>Views in an existing project</h3>
          <p class="text-muted-2">Two steps. At build time a Roslyn source generator turns every <code>.vbhtml</code> into a class inheriting <code>RazorPage(Of TModel)</code> in your own assembly, so nothing is compiled at run time.</p>
          {code(mvc_ref)}
        </div>
        <div class="col-lg-6">
          <h3>Blazor components</h3>
          <p class="text-muted-2">A <code>.vbrazor</code> file is compiled into a real <code>ComponentBase</code>. <code>dotnet new blazor -lang VB</code> accepts <code>--interactivity None|Server|WebAssembly|Auto</code>.</p>
          {code(blazor)}
        </div>
      </div>

      <div class="row g-4 mb-5">
        <div class="col-lg-6">
          <h3>Templates</h3>
          <div class="table-wrap">
            <table class="table">
              <caption class="visually-hidden">Project templates</caption>
              <thead><tr><th scope="col">Command</th><th scope="col">What you get</th></tr></thead>
              <tbody>
                <tr><td><code>dotnet new mvc -lang VB</code></td><td>MVC with <code>.vbhtml</code> views</td></tr>
                <tr><td><code>dotnet new webapp -lang VB</code></td><td>Razor Pages</td></tr>
                <tr><td><code>dotnet new webapi -lang VB</code></td><td>Web API</td></tr>
                <tr><td><code>dotnet new web -lang VB</code></td><td>Empty ASP.NET Core</td></tr>
                <tr><td><code>dotnet new blazor -lang VB</code></td><td>Blazor app with <code>.vbrazor</code> components</td></tr>
                <tr><td><code>dotnet new vbpages</code></td><td>A site of <code>.vbpage</code> pages</td></tr>
              </tbody>
            </table>
          </div>
          {code(tmpl)}
          <p class="text-muted-2 mb-0">Rider&#8217;s New Solution dialog reads web templates from its own bundled SDK and does not list the Visual Basic ones; <code>dotnet new</code> from a terminal works and the project opens in Rider normally.</p>
        </div>
        <div class="col-lg-6">
          <h3><code>.vbpage</code> pages <span class="badge-status badge-wip align-middle ms-1">In progress</span></h3>
          <p class="text-muted-2">Classic ASP, modernised: a page is a file and a URL is a path. <code>&lt;% %&gt;</code> runs statements, <code>&lt;%= %&gt;</code> writes encoded output, <code>&lt;%== %&gt;</code> raw output. In development <code>MapVbPagesFromDisk</code> compiles pages on demand and watches the folder; in production <code>MapVbPages</code> serves them compiled in. This is the newest part of the repository and the most likely to change.</p>
          {code(vbpage)}
        </div>
      </div>
    </div>
  </section>

  <section class="section section-alt" aria-labelledby="winforms">
    <div class="container">
      <div class="row g-5 align-items-start">
        <div class="col-lg-6">
          <h2 id="winforms">Windows Forms on every desktop</h2>
          <p class="lead mt-3">The <code>Basalt.WinForms</code> package carries assemblies with the names and the public API of Microsoft&#8217;s own, drawn with Avalonia and SkiaSharp. Code written for WinForms builds and runs without changes, and looks the same on Windows, macOS and Linux.</p>
          <p class="text-muted-2">Add it to a <code>net10.0</code> project with no <code>-windows</code> suffix. <code>Basalt.Drawing</code> supplies <code>System.Drawing</code> on SkiaSharp. Native window handles, <code>WndProc</code>, ActiveX / COM controls and the Internet Explorer based <code>WebBrowser</code> are not supported.</p>
        </div>
        <div class="col-lg-6">{code(winforms)}</div>
      </div>
    </div>
  </section>

  <section class="section" aria-labelledby="ext">
    <div class="container">
      <div class="section-head">
        <h2 id="ext">Editor extensions</h2>
        <p>Without any extension, the views compile and errors are reported at the right line and column of the <code>.vbhtml</code>. What a NuGet package cannot do is teach an editor a new file type, so syntax colouring and IntelliSense need an extension. All three start the same language server, <code>vbrazor-langserver</code>, built on the parser the compiler uses.</p>
      </div>
      <div class="table-wrap mb-4">
        <table class="table">
          <caption class="visually-hidden">The three editor extensions</caption>
          <thead><tr><th scope="col"></th><th scope="col">VS Code</th><th scope="col">Rider</th><th scope="col">Visual Studio</th></tr></thead>
          <tbody>
            <tr><th scope="row">Starts the server</th><td>Yes</td><td>Yes</td><td>Yes</td></tr>
            <tr><th scope="row">Syntax colouring</th><td>TextMate grammar</td><td>File type registered</td><td>Content type registered</td></tr>
            <tr><th scope="row">Watches <code>.vb</code> files for model changes</th><td>Yes</td><td>Not yet</td><td>Not yet</td></tr>
            <tr><th scope="row">Published to a marketplace</th><td>Not yet</td><td>Not yet</td><td>Not yet</td></tr>
            <tr><th scope="row">Tried end to end in the editor</th><td>Not yet</td><td>Not yet</td><td>Not yet</td></tr>
          </tbody>
        </table>
      </div>
      <p class="note">The last row is the honest one: the pieces are in place and the server is tested directly, but none of the three has been run inside its editor yet. The server answers completion (including the model&#8217;s members), hover, diagnostics, go to definition, signature help, document symbols, folding and highlight. Rename and code actions are not yet there. Basalt itself needs no extension: the IDE runs the same parser directly.</p>
      <h3 class="mt-4">Build the server</h3>
      <p class="text-muted-2">Publish it for the machine the editor runs on (<code>osx-arm64</code>, <code>osx-x64</code>, <code>linux-x64</code> or <code>win-x64</code>); a self-contained publish needs no .NET on that machine.</p>
      {code(lang_server)}
      <p class="mb-0">Needs: Node.js 20+ for VS Code (<code>npm ci &amp;&amp; npm run compile</code>), JDK 21 for Rider (<code>./gradlew buildPlugin</code>), and the Visual Studio extension development workload on Windows for Visual Studio.</p>
    </div>
  </section>
</main>
"""
    body += footer()
    (OUT / "packages.html").write_text(body, encoding="utf-8")


# ---------------------------------------------------------------- feature pages

ROOT_PAGE_LINK = re.compile(r'href="(index|features|packages)\.html(#[^"]*)?"')
SAMPLE_BLOCK = re.compile(r'<pre data-lang="([a-z]+)"><code>(.*?)</code></pre>', re.S)
HEADER_COMMENT = re.compile(r"\s*<!--\s*(summary|related):\s*(.*?)\s*-->", re.S)

VB_KEYWORDS = frozenset("""
addhandler addressof alias and andalso array as async await byref byval call case
catch class const continue default delegate dim do each else elseif end enum erase
error event exit false finally for friend function get global gosub goto handles if
implements imports in inherits interface is isnot iterator like loop me mod module
mustinherit mustoverride mybase namespace narrowing new next not nothing
notinheritable notoverridable of operator option optional or orelse overloads
overridable overrides paramarray partial private property protected public raiseevent
readonly redim removehandler resume return select set shadows shared static step
structure sub synclock then throw to true try until using when while widening with
withevents writeonly xor yield
""".split())
# After one of these words the next name is a type: As String, New List(Of T), Of Integer.
VB_TYPE_LEADS = frozenset(["as", "new", "of"])
VB_TOKEN = re.compile(
    r"(?P<comment>'.*)"
    r'|(?P<string>"(?:""|[^"])*"?)'
    r"|(?P<word>[A-Za-z_]\w*)"
    r"|(?P<dot>\.)"
    r"|(?P<space>\s+)"
    r"|(?P<other>.)"
)
# REM starts a comment only as the first word of a line; elsewhere it is an ordinary name.
VB_REM_LINE = re.compile(r"(\s*)(REM(?:\s.*)?)$", re.IGNORECASE)


def parse_fragment(source):
    """Splits a fragment into its summary, its related slugs and its body.

    The summary and related comments are read from the top, in either order."""
    summary = ""
    related = []
    rest = source
    header = HEADER_COMMENT.match(rest)
    while header:
        if header.group(1) == "summary":
            summary = header.group(2).strip()
        else:
            related = [name.strip() for name in header.group(2).split(",") if name.strip()]
        rest = rest[header.end():]
        header = HEADER_COMMENT.match(rest)
    return summary, related, rest.strip()


def fragment_path(item):
    return FRAGMENTS / f"{item['slug']}.html"


def fragment_exists(item):
    return fragment_path(item).is_file()


def vb_token_class(kind, text, state):
    """The CSS class of one Visual Basic token, and the type state after it.

    The state is "expect" after As, New or Of, "name" inside a type name and
    "dotted" after the dot of a qualified type, so that System.Text.StringBuilder
    is coloured as one type."""
    if kind == "word":
        lowered = text.lower()
        if lowered in VB_KEYWORDS:
            return "k", ("expect" if lowered in VB_TYPE_LEADS else "")
        if state in ("expect", "dotted"):
            return "t", "name"
        return "", ""
    if kind == "dot":
        return "", ("dotted" if state == "name" else "")
    if kind == "space":
        return "", state
    if kind == "string":
        return "s", ""
    if kind == "comment":
        return "c", ""
    return "", ""


def highlight_vb_line(line):
    remark = VB_REM_LINE.match(line)
    if remark:
        return E(remark.group(1)) + f'<span class="c">{E(remark.group(2))}</span>'
    pieces = []
    state = ""
    for token in VB_TOKEN.finditer(line):
        text = token.group()
        css, state = vb_token_class(token.lastgroup, text, state)
        escaped = E(text)
        pieces.append(f'<span class="{css}">{escaped}</span>' if css else escaped)
    return "".join(pieces)


def highlight_vb(text):
    """Colours Visual Basic source. `text` is raw, unescaped text; the result is escaped HTML.

    The fragment is unescaped before this runs, so the tokenizer sees the real
    quotes and apostrophes whatever entity the writer used. A string swallows
    the apostrophes inside it, and a comment swallows the quotes after its apostrophe."""
    return "\n".join(highlight_vb_line(line) for line in text.split("\n"))


def highlight_sample(text, language):
    if language == "vb":
        return highlight_vb(text)
    if language == "sh":
        return sh(text)
    return E(text)


def code_sample(match):
    language = match.group(1)
    text = html.unescape(match.group(2)).strip("\n")
    return code(highlight_sample(text, language), language)


def link_to_root_page(match):
    """A link to index, features or packages from features/ has to climb one folder."""
    fragment_part = match.group(2) or ""
    return f'href="../{match.group(1)}.html{fragment_part}"'


def render_fragment(body):
    """Turns a fragment written by hand into the markup of a feature page."""
    linked = ROOT_PAGE_LINK.sub(link_to_root_page, body)
    wrapped = linked.replace("<table>", '<div class="table-wrap"><table class="table">')
    wrapped = wrapped.replace("</table>", "</table></div>")
    return SAMPLE_BLOCK.sub(code_sample, wrapped)


def related_html(item, related_slugs):
    """The "Related features" cards. A slug without a page of its own is skipped, so no card links nowhere."""
    by_slug = {feature["slug"]: feature for feature in F}
    cards = []
    for name in related_slugs:
        target = by_slug.get(name)
        if target is item:
            warn(f"{item['slug']}.html lists itself as related; skipped")
            continue
        if target is None or not fragment_exists(target):
            warn(f"{item['slug']}.html lists {name!r}, which has no page; skipped")
            continue
        cards.append(
            f'      <div class="col-md-6 col-xl-4"><a class="card-tile related" href="{target["slug"]}.html">'
            f'<h3>{target["title"]}</h3><p>{E(plain_text(target["text"]))}</p></a></div>\n'
        )
    if not cards:
        return ""
    return (
        '    <section class="related-block" aria-labelledby="related-title">\n'
        '      <h2 id="related-title">Related features</h2>\n'
        '      <div class="row g-3">\n'
        + "".join(cards)
        + "      </div>\n"
        "    </section>\n"
    )


def pager_html(item):
    """Links to the previous and next feature pages of the same group. Features without a page are passed over."""
    group = [feature for feature in F if feature["cat"] == item["cat"] and fragment_exists(feature)]
    position = group.index(item)
    previous = group[position - 1] if position > 0 else None
    following = group[position + 1] if position + 1 < len(group) else None
    if previous is None and following is None:
        return ""
    before = "<div></div>"
    if previous is not None:
        before = (
            f'<a class="pager-link" href="{previous["slug"]}.html"><small>&larr; Previous</small>'
            f'<span>{previous["title"]}</span></a>'
        )
    after = "<div></div>"
    if following is not None:
        after = (
            f'<a class="pager-link next" href="{following["slug"]}.html"><small>Next &rarr;</small>'
            f'<span>{following["title"]}</span></a>'
        )
    return f'    <nav class="pager" aria-label="Previous and next features">{before}{after}</nav>\n'


def feature_page(item, source):
    """The whole page of one feature: its header from the table, and its fragment in a reading column."""
    summary, related_slugs, fragment = parse_fragment(source)
    if not summary:
        warn(f"{item['slug']}.html has no summary comment; the card text is used as its description")
        summary = plain_text(item["text"])
    if len(summary) > 160:
        warn(f"the summary of {item['slug']}.html is {len(summary)} characters; keep it under 160")

    category = item["cat"]
    body = head(f"{plain_text(item['title'])} — Basalt", summary, "features.html", prefix="../")
    body += nav("features.html", prefix="../")
    body += f"""<main id="main">
  <div class="page-head">
    {honeycomb(columns=16, rows=5)}
    <div class="container">
      <nav aria-label="Breadcrumb">
        <ol class="crumbs">
          <li><a href="../features.html">Features</a></li>
          <li><a href="../features.html#{category}">{CATEGORY_NAMES[category]}</a></li>
          <li aria-current="page">{item['title']}</li>
        </ol>
      </nav>
      <div class="feature-title">
        <span class="hex hex-ember" aria-hidden="true"><i class="bi {item['icon']}"></i></span>
        <h1>{item['title']}</h1>{status_badge(item)}
      </div>
      <p class="lead mb-0" style="max-width:46rem">{item['text']}</p>
      {keys_html(item)}
    </div>
  </div>

  <div class="container py-5">
    <article class="prose">
{render_fragment(fragment)}
    </article>
{related_html(item, related_slugs)}{pager_html(item)}  </div>
</main>
"""
    body += footer(prefix="../")
    return body


def build_feature_pages():
    """Writes features/<slug>.html for every feature that has a fragment.

    Returns the number of pages written and the slugs of the features without a fragment."""
    feature_out = OUT / "features"
    feature_out.mkdir(parents=True, exist_ok=True)
    written = 0
    missing = []
    for item in F:
        if not fragment_exists(item):
            warn(f"no fragment {fragment_path(item).name} for {plain_text(item['title'])}; its page is skipped")
            missing.append(item["slug"])
            continue
        source = fragment_path(item).read_text(encoding="utf-8")
        (feature_out / f"{item['slug']}.html").write_text(feature_page(item, source), encoding="utf-8")
        written += 1
    return written, missing


if __name__ == "__main__":
    build_index()
    build_features()
    build_packages()
    written, missing = build_feature_pages()
    print(len(F), "features")
    print(f"{written} feature pages written, {len(missing)} fragments missing")
