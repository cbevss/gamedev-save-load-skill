# Evals

`evals.json` holds trigger cases (prompts that should and should not activate the skill) and task cases with rubrics.

How a case is run: give the prompt to a fresh session once with the skill installed and once without, keep the transcripts, and mark each rubric item as met or not met from the answer text and any files produced. Trigger cases check only whether the skill was invoked, and negative cases name the skill that should handle the prompt instead.

How it is scored: a task case scores the share of rubric items met; compare the with-skill and without-skill totals for the same case. A rubric item counts as met only when the answer states it specifically (for example it names `System.Formats.Nrbf`, not just "use a safe reader"). Repeat runs, since single runs vary.
