// The part of the C++ runtime meshoptimizer needs, so that the libraries link none: its only allocations go
// through operator new. Out of memory ends the process, as an exception could not cross into .NET anyway.
// -fvisibility-global-new-delete=force-hidden keeps these out of the libraries' exports.
#include <stddef.h>
#include <stdlib.h>

void* operator new(size_t size)
{
	void* block = malloc(size ? size : 1);
	if (!block)
		abort();
	return block;
}

void operator delete(void* block) noexcept
{
	free(block);
}

void operator delete(void* block, size_t) noexcept
{
	free(block);
}
