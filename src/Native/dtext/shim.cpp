// C entry points for SpankBank.Core.Text.DText (P/Invoke). The parser itself is e621ng's dtext 2.0.7 (MIT), see LICENSE.txt.
#include "dtext.h"

#include <cstdlib>
#include <cstring>

extern "C" {

// Parses `input` (UTF-8, `length` bytes). Returns a malloc'd, NUL-terminated HTML string (free it with dtext_free) and a
// malloc'd array of the post ids that thumbs asked for, or null when the text could not be parsed.
char* dtext_parse(const char* input, int length, int inline_mode, int allow_color, int max_thumbs, const char* base_url,
                  long** post_ids, int* post_count) {
  try {
    DTextOptions options;
    options.f_inline = inline_mode != 0;
    options.allow_color = allow_color != 0;
    options.max_thumbs = max_thumbs;
    if (base_url != nullptr) options.base_url = base_url;

    DTextResult result = StateMachine::parse_dtext(std::string_view(input, static_cast<size_t>(length)), options);

    char* html = static_cast<char*>(std::malloc(result.dtext.size() + 1));
    if (html == nullptr) return nullptr;
    std::memcpy(html, result.dtext.c_str(), result.dtext.size() + 1);

    *post_count = static_cast<int>(result.posts.size());
    *post_ids = static_cast<long*>(std::malloc(sizeof(long) * (result.posts.size() + 1)));
    for (size_t i = 0; i < result.posts.size(); i++) (*post_ids)[i] = result.posts[i];
    return html;
  } catch (...) {
    return nullptr;
  }
}

void dtext_free(void* pointer) { std::free(pointer); }

}
