# Installed skills

These skills are installed here as committed copies. They are not fetched at run
time: an upstream edit would otherwise change what an unattended run does
without anyone reviewing it, and a network install adds a failure mode at
whatever hour the run wakes.

| Skill | Source | Upstream commit |
|---|---|---|
| `night-shift-setup` | `factoryengineering/skills` | `88b3945549df0d3ee05f057793f6c3613d64db8f` |
| `night-shift-worker` | `factoryengineering/skills` | `88b3945549df0d3ee05f057793f6c3613d64db8f` |
| `refining-issues` | `factoryengineering/skills` | `88b3945549df0d3ee05f057793f6c3613d64db8f` |
| `degrees-of-freedom` | `michaellperry/skills` | `f528e6bffd7f8660be360f0b302c0a10fecf9acd` |

The worker, `refining-issues`, and `degrees-of-freedom` commits are those
recorded by `jinaga.js`, whose installed copies these are identical to (apart
from the `.openskills.json` install marker). `night-shift-setup` was installed
in the same pass as the worker; its commit is assumed to be the worker's and has
not been verified against upstream.

To take an upstream change, re-copy the skill directory from its source, update
its commit above, and read the diff before you push. Local edits to an installed
skill belong upstream instead, or the next update silently reverts them.
