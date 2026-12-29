package com.anixias.celvi.projects

import java.io.File

object CelviModules {
	private val declaration = Regex("""^\uFEFF?[ \t]*mod[ \t]+([\p{L}\p{N}_.]+)""", RegexOption.MULTILINE)

	fun moduleFor(project: File, folder: File): String {
		val root = project.parentFile
		val module = findRootModule(root) ?: listOf(project.nameWithoutExtension)
		return (module + foldersBetween(root, folder)).joinToString(".")
	}

	private fun findRootModule(root: File): List<String>? {
		val pending = ArrayDeque(listOf(root))
		while (pending.isNotEmpty()) {
			val directory = pending.removeFirst()
			val entries = directory.listFiles().orEmpty().sortedBy { it.name }
			if (directory != root && entries.any { it.extension == "celp" })
				continue

			val folders = foldersBetween(root, directory)
			for (file in entries.filter { it.isFile && it.extension == "ce" }) {
				val module = readModule(file)
				if (module.size > folders.size && module.takeLast(folders.size) == folders)
					return module.dropLast(folders.size)
			}

			pending += entries.filter { it.isDirectory }
		}

		return null
	}

	private fun readModule(file: File) = declaration.find(file.readText())?.groupValues?.get(1)?.split('.').orEmpty()

	private fun foldersBetween(root: File, folder: File) =
		folder.relativeTo(root).invariantSeparatorsPath.split('/').filter { it.isNotEmpty() }
}
