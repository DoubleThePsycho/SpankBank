e621ng's DText parser (https://github.com/e621ng/dtext, tag 2.0.7, the version e621ng's Gemfile pins), MIT licensed:
see THIRD-PARTY-NOTICES.md. dtext.cpp is the generated parser (from dtext.cpp.rl), dtext.h its header, both unchanged.
shim.cpp is ours (C entry points for P/Invoke); build.sh makes out/libdtext.so, which the SpankBank.Core build copies next
to the assemblies. To update: replace dtext.cpp and dtext.h from the new tag and bump the pin in docs/e621ng-upstream.md.
