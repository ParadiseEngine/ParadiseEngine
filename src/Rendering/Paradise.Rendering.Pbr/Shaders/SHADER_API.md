# PBR shader API

A game's material shaders include this package's headers (`Common/pbrCore.slang`, through the
include path `build/Paradise.Rendering.Pbr.targets` adds) and call into them. This file says which
of their names a game shader may rely on, and what each version of that API changed.

The version is `PARADISE_PBR_SHADER_API`, an integer defined in `Common/shaderApi.slang` (which
`pbrCore.slang` includes). A game shader can test it with `#if PARADISE_PBR_SHADER_API >= 2`.

(Work in progress: the API list and the changelog follow in this pull request.)
