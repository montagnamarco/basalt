package com.basalt.vbrazor

import com.intellij.openapi.Disposable
import com.intellij.openapi.project.Project
import com.intellij.openapi.vfs.VirtualFile
import com.intellij.openapi.vfs.VirtualFileManager
import com.intellij.openapi.vfs.newvfs.BulkFileListener
import com.intellij.openapi.vfs.newvfs.events.VFileEvent
import com.intellij.openapi.vfs.newvfs.events.VFileCreateEvent
import com.intellij.openapi.vfs.newvfs.events.VFileDeleteEvent
import com.intellij.openapi.vfs.newvfs.events.VFileMoveEvent
import com.intellij.openapi.vfs.newvfs.events.VFilePropertyChangeEvent
import com.intellij.platform.lsp.api.LspServerManager
import com.intellij.platform.lsp.api.LspServerState
import com.intellij.util.messages.MessageBusConnection
import org.eclipse.lsp4j.DidChangeWatchedFilesParams
import org.eclipse.lsp4j.FileChangeType
import org.eclipse.lsp4j.FileEvent

/** Forwards model and project file changes to the compilation-backed server. */
class VbHtmlWatchedFilesService(private val project: Project) : Disposable {

    private val connection: MessageBusConnection = project.messageBus.connect(this)

    init {
        connection.subscribe(VirtualFileManager.VFS_CHANGES, object : BulkFileListener {
            override fun after(events: List<VFileEvent>) {
                notifyServer(events)
            }
        })
    }

    override fun dispose() = Unit

    private fun notifyServer(events: List<VFileEvent>) {
        val fileEvents = events
            .flatMap(::toFileEvents)
            .distinctBy { it.uri }

        if (fileEvents.isEmpty()) return

        val server = LspServerManager.getInstance(project)
            .getServersForProvider(VbHtmlLspServerSupportProvider::class.java)
            .firstOrNull { it.state == LspServerState.Running }
            ?: return

        server.sendNotification { lsp ->
            lsp.workspaceService.didChangeWatchedFiles(DidChangeWatchedFilesParams(fileEvents))
        }
    }

    private fun toFileEvents(event: VFileEvent): List<FileEvent> {
        val fileEvents = mutableListOf<FileEvent>()
        val fileChangeType = when (event) {
            is VFileCreateEvent, is VFileMoveEvent -> FileChangeType.Created
            is VFileDeleteEvent -> FileChangeType.Deleted
            is VFilePropertyChangeEvent -> if (event.propertyName == VirtualFile.PROP_NAME) {
                FileChangeType.Created
            } else {
                FileChangeType.Changed
            }
            else -> FileChangeType.Changed
        }

        if (isRelevantFile(event.path)) {
            fileEvents.add(FileEvent(event.path.toFileUri(), fileChangeType))
        }

        if (event is VFileMoveEvent && isRelevantFile(event.oldPath)) {
            fileEvents.add(FileEvent(event.oldPath.toFileUri(), FileChangeType.Deleted))
        }

        if (event is VFilePropertyChangeEvent &&
            event.propertyName == VirtualFile.PROP_NAME) {
            val oldName = event.oldValue?.toString() ?: return fileEvents
            val oldPath = event.path.substringBeforeLast('/') + "/" + oldName
            if (isRelevantFile(oldPath)) {
                fileEvents.add(FileEvent(oldPath.toFileUri(), FileChangeType.Deleted))
            }
        }

        return fileEvents
    }

    private fun isRelevantFile(path: String): Boolean {
        val projectPath = project.basePath ?: return false
        val normalizedProjectPath = projectPath.trimEnd('/', '\\') + java.io.File.separator
        val normalizedFilePath = path.replace('\\', '/')

        if (!normalizedFilePath.startsWith(normalizedProjectPath.replace('\\', '/'))) return false

        val fileName = path.substringAfterLast('/').substringAfterLast('\\')

        return fileName.endsWith(".vb", ignoreCase = true) ||
            fileName.endsWith(".vbproj", ignoreCase = true) ||
            fileName.endsWith(".sln", ignoreCase = true) ||
            fileName.endsWith(".slnx", ignoreCase = true)
    }

    private fun String.toFileUri(): String = java.io.File(this).toURI().toString()
}
