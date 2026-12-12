"""Align old and new lines and mark changed character spans."""

from difflib import SequenceMatcher
import re

from update_tracker import TEXT_LIMIT


LINE_ENDINGS = {"\r\n": "CRLF", "\n": "LF", "\r": "CR", "": "no newline"}
TOKENS = re.compile(r"[^\W\d]\w*(?:\.[^\W\d]\w*)*|\d+(?:\.\d+)?|[ \t]+|.")


def span(text, changed=False):
    return {"text": text, "changed": changed}


def line(number, spans, changed=False):
    return {"number": number + 1, "spans": spans, "changed": changed}


def character_changes(before, after):
    old, new = [], []
    prefix = 0
    for left, right in zip(before, after):
        if left != right:
            break
        prefix += 1
    if prefix:
        old.append(span(before[:prefix]))
        new.append(span(after[:prefix]))
    before, after = before[prefix:], after[prefix:]
    suffix = 0
    for left, right in zip(reversed(before), reversed(after)):
        if left != right:
            break
        suffix += 1
    a, b = len(before) - suffix, len(after) - suffix
    left, right = before[:a], after[:b]
    matcher = SequenceMatcher(None, left, right, autojunk=max(a, b) > 4096)
    for tag, i, j, k, l in matcher.get_opcodes():
        if i < j:
            old.append(span(left[i:j], tag != "equal"))
        if k < l:
            new.append(span(right[k:l], tag != "equal"))
    if suffix:
        old.append(span(before[a:]))
        new.append(span(after[b:]))
    return old, new


def inline_changes(before, after):
    # Match identifiers first so repeated qualifiers do not borrow letters from deleted tokens.
    left, right = TOKENS.findall(before), TOKENS.findall(after)
    old, new = [], []
    matcher = SequenceMatcher(None, left, right, autojunk=max(len(left), len(right)) > 4096)
    for tag, i, j, k, l in matcher.get_opcodes():
        old_text, new_text = "".join(left[i:j]), "".join(right[k:l])
        if tag == "replace":
            old_spans, new_spans = character_changes(old_text, new_text)
            old.extend(old_spans)
            new.extend(new_spans)
        else:
            if old_text:
                old.append(span(old_text, tag != "equal"))
            if new_text:
                new.append(span(new_text, tag != "equal"))
    return old, new


def replacement_pairs(old, new):
    """Keep insertions beside an edited line from shifting all pairings."""
    m, n = len(old), len(new)
    if m == n == 1 or (m == n and m * n > 1024):
        yield from ((i, i) for i in range(m))
        return
    if m * n > 1024:
        yield from ((i, None) for i in range(m))
        yield from ((None, j) for j in range(n))
        return

    scores = [[0.0] * (n + 1) for _ in range(m + 1)]
    pair = set()
    for i in reversed(range(m)):
        for j in reversed(range(n)):
            skip = max(scores[i + 1][j], scores[i][j + 1])
            similarity = SequenceMatcher(None, old[i].rstrip("\r\n"), new[j].rstrip("\r\n")).ratio()
            score = similarity + scores[i + 1][j + 1]
            if similarity >= 0.45 and score >= skip:
                scores[i][j] = score
                pair.add((i, j))
            else:
                scores[i][j] = skip
    i = j = 0
    while i < m or j < n:
        if (i, j) in pair:
            yield i, j
            i += 1
            j += 1
        elif i < m and (j == n or scores[i + 1][j] >= scores[i][j + 1]):
            yield i, None
            i += 1
        else:
            yield None, j
            j += 1


def side_by_side_diff(old, new):
    if old is None or new is None or max(len(old), len(new)) > TEXT_LIMIT:
        return None

    # Keep line endings so a change from CRLF to LF or a missing final newline is visible.
    before, after = (re.findall(r"[^\r\n]*(?:\r\n|\n|\r)|[^\r\n]+$", text) for text in (old, new))
    if max(len(before), len(after)) > 20_000:
        return None

    rows = []
    cursor = 0
    for group in SequenceMatcher(None, before, after).get_grouped_opcodes(3):
        if group[0][1] > cursor:
            rows.append({"skipped": group[0][1] - cursor})
        for tag, i, j, k, l in group:
            if tag == "equal":
                pairs = zip(range(i, j), range(k, l))
            elif tag == "replace":
                pairs = ((i + a if a is not None else None, k + b if b is not None else None)
                         for a, b in replacement_pairs(before[i:j], after[k:l]))
            elif tag == "delete":
                pairs = ((a, None) for a in range(i, j))
            else:
                pairs = ((None, b) for b in range(k, l))

            for a, b in pairs:
                left = before[a].rstrip("\r\n") if a is not None else ""
                right = after[b].rstrip("\r\n") if b is not None else ""
                if tag == "replace" and a is not None and b is not None:
                    old_spans, new_spans = inline_changes(left, right)
                    old_end, new_end = before[a][len(left):], after[b][len(right):]
                    if old_end != new_end:
                        old_spans.append(span("  [" + LINE_ENDINGS[old_end] + "]", True))
                        new_spans.append(span("  [" + LINE_ENDINGS[new_end] + "]", True))
                else:
                    old_spans, new_spans = [span(left, tag != "equal")], [span(right, tag != "equal")]
                rows.append({"before": line(a, old_spans, tag != "equal") if a is not None else None,
                             "after": line(b, new_spans, tag != "equal") if b is not None else None})
            cursor = j
    if rows and cursor < len(before):
        rows.append({"skipped": len(before) - cursor})
    return rows
